const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const test = require('node:test')

const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor
const workflowDirectory = path.resolve(__dirname, '..')
const runUrl = 'https://github.com/microsoft/VFSForGit/actions/runs/90'
const context = {
  serverUrl: 'https://github.com',
  repo: { owner: 'microsoft', repo: 'VFSForGit' },
  runId: 100,
}

function stepScript(file, name) {
  const text = fs.readFileSync(path.join(workflowDirectory, file), 'utf8').replace(/\r\n/g, '\n')
  const marker = `    - name: ${name}\n`
  const start = text.indexOf(marker)
  assert.notEqual(start, -1, `Missing step: ${name}`)
  const rest = text.slice(start + marker.length)
  const step = rest.split(/^    - name: /m)[0]
  const match = step.match(/^(\s*)script: \|\n/m)
  assert.ok(match, `Missing script: ${name}`)
  const indentation = match[1].length + 2
  const script = step.slice(match.index + match[0].length).split('\n')
    .map((line) => line.slice(indentation)).join('\n')
  return new AsyncFunction('github', 'context', 'core', 'process', 'console', script)
}

const lookup = stepScript('build.yaml', 'Look for prior successful runs')
const normalize = stepScript('build.yaml', 'Validate prior successful run')
const consumers = ['build.yaml', 'functional-tests.yaml', 'upgrade-tests.yaml']
  .map((file) => [file, stepScript(file, 'Skip this job if there is a previous successful run')])

function fixture(options = {}) {
  const messages = { info: [], warning: [], notice: [], log: [] }
  const outputs = {}
  const core = Object.fromEntries(['info', 'warning', 'notice']
    .map((level) => [level, (message) => messages[level].push(String(message))]))
  core.setOutput = (name, value) => { outputs[name] = value }
  const current = {
    workflow_id: 1, head_sha: 'commit', head_commit: { tree_id: 'tree' },
    ...options.current,
  }
  const prior = {
    id: 90, html_url: runUrl, head_sha: 'commit', head_commit: { tree_id: 'tree' },
    status: 'completed', conclusion: 'success', event: 'push',
    ...options.prior,
  }
  const github = {
    rest: {
      actions: {
        getWorkflowRun: async ({ run_id }) => {
          if (run_id === context.runId) {
            if (options.initialError) throw options.initialError
            return { data: current }
          }
          if (options.referenceError) throw options.referenceError
          return { data: options.reference ?? prior }
        },
        listWorkflowRuns: async () => {
          if (options.listError) throw options.listError
          return { data: { workflow_runs: options.runs ?? [prior] } }
        },
        listJobsForWorkflowRun: async ({ run_id }) => {
          if (options.jobsError) throw options.jobsError
          return { data: { jobs: options.jobs ?? [{ name: 'Validation', id: run_id }] } }
        },
      },
      checks: {
        listAnnotations: async ({ check_run_id }) => {
          if (options.annotationError) throw options.annotationError
          return { data: options.annotationsByJob?.[check_run_id] ?? options.annotations ?? [] }
        },
      },
    },
  }
  async function invoke(script, value) {
    return script(github, context, core,
      { env: { PRIOR_SUCCESS_URL: value } },
      { log: (message) => messages.log.push(String(message)) })
  }
  return { invoke, messages, outputs }
}

for (const stage of ['initialError', 'listError', 'jobsError', 'annotationError']) {
  test(`HTTP 502 at ${stage} runs the build and tests`, async () => {
    const state = fixture({ [stage]: new Error('HTTP 502 Bad Gateway') })
    assert.equal(await state.invoke(lookup), '')
    assert.equal(state.messages.notice.length, 0)
    assert.match([...state.messages.warning, ...state.messages.log].join('\n'), /502/)
  })
}

test('no earlier run returns an explicit empty string', async () => {
  const state = fixture({ runs: [] })
  assert.equal(await state.invoke(lookup), '')
  assert.match(state.messages.info.join('\n'), /No earlier successful run/)
})

test('a valid earlier run retains its URL and skip notice', async () => {
  const state = fixture()
  assert.equal(await state.invoke(lookup), runUrl)
  assert.deepEqual(state.messages.notice, [`Skipping: There already is a successful run: ${runUrl}`])
  assert.equal(await state.invoke(normalize, runUrl), true)
  assert.equal(state.outputs.url, runUrl)
  for (const [, consumer] of consumers) assert.equal(await state.invoke(consumer, runUrl), true)
})

test('a tree-same run retains reuse when its commit differs', async () => {
  const state = fixture({ prior: { head_sha: 'other-commit' } })
  assert.equal(await state.invoke(lookup), runUrl)
})

test('a different source does not become an earlier success', async () => {
  const state = fixture({ prior: { head_sha: 'other-commit', head_commit: { tree_id: 'other-tree' } } })
  assert.equal(await state.invoke(lookup), '')
})

const invalidValues = [
  undefined, null, '', 'undefined', 'null', 'true', '90', 90, {}, [],
  `${runUrl}\n`, `${runUrl}\r\n`, ` ${runUrl}`, `${runUrl} `,
  `${runUrl}?attempt=1`, `${runUrl}/jobs/1`, `${runUrl}extra`,
  runUrl.replace('/90', '/0'), runUrl.replace('/90', '/-1'),
  runUrl.replace('/90', '/01'), runUrl.replace('/90', '/1.5'),
  runUrl.replace('https:', 'http:'), runUrl.replace('github.com', 'example.com'),
  runUrl.replace('VFSForGit', 'other'), runUrl.replace('microsoft', 'other'),
  '${process.exit(1)}',
]

for (const value of invalidValues) {
  test(`malformed output ${JSON.stringify(value)} cannot skip work`, async () => {
    const state = fixture()
    assert.equal(await state.invoke(normalize, value), false)
    assert.equal(state.outputs.url, '')
    for (const [file, consumer] of consumers) {
      assert.equal(await state.invoke(consumer, value), false, file)
    }
  })
}

for (const value of invalidValues) {
  test(`malformed API run URL ${JSON.stringify(value)} cannot become a prior success`, async () => {
    const state = fixture({ prior: { html_url: value } })
    assert.equal(await state.invoke(lookup), '')
    assert.equal(state.messages.notice.length, 0)
  })
}

for (const current of [
  { workflow_id: undefined }, { workflow_id: null }, { workflow_id: 0 },
  { head_sha: undefined }, { head_sha: '' }, { head_commit: null },
  { head_commit: {} }, { head_commit: { tree_id: '' } },
]) {
  test(`incomplete current metadata ${JSON.stringify(current)} cannot reuse a run`, async () => {
    const state = fixture({ current, prior: { head_sha: 'other', head_commit: {} } })
    assert.equal(await state.invoke(lookup), '')
  })
}

test('a candidate URL must identify the listed run', async () => {
  const state = fixture({ prior: { id: 80 } })
  assert.equal(await state.invoke(lookup), '')
})

function skipAnnotation(url) {
  return [{ message: `Skipping: There already is a successful run: ${url}` }]
}

for (const options of [
  { jobs: [] },
  { annotations: skipAnnotation('') },
  { annotations: skipAnnotation('undefined') },
  { annotations: skipAnnotation(`${runUrl}\n`) },
  { annotations: skipAnnotation(`${runUrl}/jobs/1`) },
  { annotations: skipAnnotation(runUrl), referenceError: new Error('HTTP 502 Bad Gateway') },
  { annotations: skipAnnotation(runUrl), reference: { status: 'completed', conclusion: 'failure' } },
  { annotations: skipAnnotation(runUrl), reference: { status: 'in_progress', conclusion: null } },
  { annotations: skipAnnotation(runUrl), reference: { status: 'completed', conclusion: 'success', event: 'pull_request' } },
  { annotations: skipAnnotation(runUrl), reference: { status: 'completed', conclusion: 'success', event: 'push' } },
  { annotations: skipAnnotation(runUrl), reference: {
    id: 80, html_url: runUrl, status: 'completed', conclusion: 'success', event: 'push',
  } },
  { annotations: skipAnnotation(runUrl), reference: {
    id: 90, html_url: runUrl.replace('/90', '/80'), status: 'completed', conclusion: 'success', event: 'push',
  } },
  { annotations: skipAnnotation(runUrl) },
]) {
  test(`an unverifiable skip chain cannot skip work: ${JSON.stringify(options)}`, async () => {
    const state = fixture(options)
    assert.equal(await state.invoke(lookup), '')
    assert.equal(state.messages.notice.length, 0)
  })
}

test('a verified skip chain returns the actual successful run URL', async () => {
  const actualUrl = runUrl.replace('/90', '/80')
  const state = fixture({
    annotationsByJob: { 90: skipAnnotation(actualUrl) },
    reference: { id: 80, html_url: actualUrl, status: 'completed', conclusion: 'success', event: 'push' },
  })
  assert.equal(await state.invoke(lookup), actualUrl)
  assert.deepEqual(state.messages.notice, [`Skipping: There already is a successful run: ${actualUrl}`])
})
