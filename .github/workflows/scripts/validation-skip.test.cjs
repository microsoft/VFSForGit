const assert = require('node:assert/strict')
const { readFileSync } = require('node:fs')
const { join } = require('node:path')
const { test } = require('node:test')

const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor
const workflows = join(__dirname, '..')
const context = {
  serverUrl: 'https://github.com',
  repo: { owner: 'microsoft', repo: 'VFSForGit' },
  runId: 100,
}
const runUrl = (id) => `${context.serverUrl}/microsoft/VFSForGit/actions/runs/${id}`

// Execute the workflow's actual inline script without a YAML package dependency.
function script(file, stepName) {
  const yaml = readFileSync(join(workflows, file), 'utf8').replace(/\r\n/g, '\n')
  const step = yaml.indexOf(`- name: ${stepName}\n`)
  assert.notEqual(step, -1, `Missing step: ${stepName}`)
  const body = yaml.slice(step).match(/\n        script: \|\n((?:          [^\n]*\n|\n)+)/)
  assert.ok(body, `Missing script: ${stepName}`)
  return new AsyncFunction('github', 'context', 'core', 'process', 'console',
    body[1].replace(/^          /gm, ''))
}

const lookup = script('build.yaml', 'Look for prior successful runs')
const consumers = [
  ['validation', script('build.yaml', 'Validate prior successful run')],
  ['build', script('build.yaml', 'Skip this job if there is a previous successful run')],
  ['functional', script('functional-tests.yaml', 'Skip this job if there is a previous successful run')],
  ['upgrade', script('upgrade-tests.yaml', 'Skip this job if there is a previous successful run')],
]

function successfulRun(id = 99) {
  return {
    id,
    html_url: runUrl(id),
    workflow_id: 1,
    head_sha: 'commit',
    head_commit: { tree_id: 'tree' },
    status: 'completed',
    conclusion: 'success',
    event: 'pull_request',
  }
}

function fixture(options = {}) {
  const logs = { info: [], warning: [], notice: [] }
  const outputs = {}
  const core = Object.fromEntries(Object.keys(logs).map((level) =>
    [level, (message) => logs[level].push(message)]))
  core.setOutput = (name, value) => { outputs[name] = value }
  const respond = (operation, value, id) => {
    if (options.fail === operation || options.fail === `${operation}:${id}`) {
      throw new Error('HTTP 502 Bad Gateway')
    }
    return { data: value }
  }
  const github = {
    rest: {
      actions: {
        getWorkflowRun: async ({ run_id }) => respond('get', Number(run_id) === context.runId
          ? { ...successfulRun(context.runId), ...options.currentRun }
          : (options.referencedRun || successfulRun(Number(run_id))), run_id),
        listWorkflowRuns: async () => respond('runs', {
          workflow_runs: options.runs || [successfulRun()],
        }),
        listJobsForWorkflowRun: async ({ run_id }) => respond('jobs', {
          jobs: options.jobs || [{ name: 'Validation', id: Number(run_id) }],
        }, run_id),
      },
      checks: {
        listAnnotations: async ({ check_run_id }) => respond('annotations',
          options.annotations?.[check_run_id] || [], check_run_id),
      },
    },
  }
  const execute = (code, url) => code(github, context, core,
    { env: { PRIOR_SUCCESS_URL: url } }, { log: (message) => logs.info.push(message) })
  return { execute, logs, outputs }
}

const skipNotice = (url) => ({ message: `Skipping: There already is a successful run: ${url}` })

test('lookup failures return an empty string and do not announce a skip', async (t) => {
  for (const fail of ['get', 'runs', 'jobs', 'annotations', 'get:98']) {
    await t.test(fail, async () => {
      const f = fixture({ fail, annotations: { 99: [skipNotice(runUrl(98))] } })
      assert.equal(await f.execute(lookup), '')
      assert.ok(f.logs.warning.some((message) => message.includes('HTTP 502')))
      assert.deepEqual(f.logs.notice, [])
    })
  }
})

test('no earlier successful run returns an empty string', async () => {
  const f = fixture({ runs: [] })
  assert.equal(await f.execute(lookup), '')
  assert.ok(f.logs.info.some((message) => message.includes('No earlier successful run')))
  assert.deepEqual(f.logs.notice, [])
})

test('missing source metadata cannot match another incomplete run', async (t) => {
  for (const patch of [
    { workflow_id: undefined }, { head_sha: undefined }, { head_sha: '' },
    { head_commit: null }, { head_commit: {} },
  ]) {
    await t.test(JSON.stringify(patch), async () => {
      const f = fixture({
        currentRun: patch,
        runs: [{ ...successfulRun(), head_sha: 'different', head_commit: {} }],
      })
      assert.equal(await f.execute(lookup), '')
      assert.ok(f.logs.warning.length)
      assert.deepEqual(f.logs.notice, [])
    })
  }
})

test('a different commit with the same tree keeps the valid reuse behavior', async () => {
  const f = fixture({ runs: [{ ...successfulRun(), head_sha: 'different' }] })
  assert.equal(await f.execute(lookup), runUrl(99))
})

test('a valid earlier run keeps the URL and skip notice', async () => {
  const f = fixture()
  assert.equal(await f.execute(lookup), runUrl(99))
  assert.deepEqual(f.logs.notice, [`Skipping: There already is a successful run: ${runUrl(99)}`])
})

test('a run without a Validation job cannot prove that real work ran', async () => {
  const f = fixture({ jobs: [] })
  assert.equal(await f.execute(lookup), '')
  assert.ok(f.logs.warning.some((message) => message.includes('No Validation job found')))
  assert.deepEqual(f.logs.notice, [])
})

test('a valid skip chain resolves to the actual successful run', async () => {
  const f = fixture({ annotations: { 99: [skipNotice(runUrl(98))] } })
  assert.equal(await f.execute(lookup), runUrl(98))
  assert.deepEqual(f.logs.notice, [`Skipping: There already is a successful run: ${runUrl(98)}`])
})

const malformedUrls = [
  undefined, null, '', 'undefined', 'null', 99, {}, true,
  'https://example.com/microsoft/VFSForGit/actions/runs/99',
  'https://github.com/other/VFSForGit/actions/runs/99',
  'https://github.com/microsoft/Other/actions/runs/99',
  runUrl(0), runUrl(-1), runUrl('01'), runUrl('1.5'),
  `${runUrl(99)}/jobs`, `${runUrl(99)}?x=1`, `${runUrl(99)}#x`,
  `${runUrl(99)}\n`, `${runUrl(99)} `, ` ${runUrl(99)}`,
  '`${process.exit(1)}`',
]

test('malformed candidate URLs never produce a skip', async (t) => {
  for (const url of malformedUrls) {
    await t.test(String(url), async () => {
      const f = fixture({ runs: [{ ...successfulRun(), html_url: url }] })
      assert.equal(await f.execute(lookup), '')
      assert.ok(f.logs.warning.length)
      assert.deepEqual(f.logs.notice, [])
    })
  }
})

test('malformed or empty chain references never produce a skip', async (t) => {
  for (const url of malformedUrls) {
    await t.test(String(url), async () => {
      const f = fixture({ annotations: { 99: [skipNotice(url)] } })
      assert.equal(await f.execute(lookup), '')
      assert.deepEqual(f.logs.notice, [])
    })
  }
})

test('unusable referenced runs never produce a skip', async (t) => {
  for (const patch of [
    { status: 'in_progress' }, { conclusion: 'failure' },
    { html_url: undefined }, { html_url: runUrl(97) }, { id: 97 },
  ]) {
    await t.test(JSON.stringify(patch), async () => {
      const f = fixture({
        annotations: { 99: [skipNotice(runUrl(98))] },
        referencedRun: { ...successfulRun(98), ...patch },
      })
      assert.equal(await f.execute(lookup), '')
      assert.deepEqual(f.logs.notice, [])
    })
  }
})

test('a cyclic skip chain runs the build and tests', async () => {
  const f = fixture({ annotations: { 99: [skipNotice(runUrl(99))] } })
  assert.equal(await f.execute(lookup), '')
  assert.ok(f.logs.warning.some((message) => message.includes('chain exceeds')))
  assert.deepEqual(f.logs.notice, [])
})

for (const [name, consumer] of consumers) {
  test(`${name} consumer rejects malformed values and accepts only a complete run URL`, async (t) => {
    for (const url of [...malformedUrls, runUrl(99)]) {
      await t.test(String(url), async () => {
        const f = fixture()
        const valid = url === runUrl(99)
        assert.equal(await f.execute(consumer, url), valid)
        if (name === 'validation') {
          assert.equal(f.outputs.url, valid ? url : '')
        }
      })
    }
  })
}
