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

function stepBlock(file, name) {
  const text = fs.readFileSync(path.join(workflowDirectory, file), 'utf8').replace(/\r\n/g, '\n')
  const marker = `    - name: ${name}\n`
  const start = text.indexOf(marker)
  assert.notEqual(start, -1, `Missing step: ${name}`)
  const rest = text.slice(start + marker.length)
  return rest.split(/^    - name: /m)[0]
}

function stepScript(file, name) {
  const step = stepBlock(file, name)
  const match = step.match(/^( *)script: \|\n/m)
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

test('workflow bindings carry only the normalized URL to guarded consumers', () => {
  const build = fs.readFileSync(path.join(workflowDirectory, 'build.yaml'), 'utf8')
  assert.match(build, /skip: \$\{\{ steps\.reuse\.outputs\.url \}\}/)
  const lookupBlock = stepBlock('build.yaml', 'Look for prior successful runs')
  assert.match(lookupBlock, /if: github\.event_name == 'push'/)
  assert.match(lookupBlock, /result-encoding: string/)
  const normalization = stepBlock('build.yaml', 'Validate prior successful run')
  assert.match(normalization, /id: reuse\b/)
  assert.match(normalization, /PRIOR_SUCCESS_URL: \$\{\{ steps\.check\.outputs\.result \}\}/)
  for (const name of [
    'Validate Microsoft Git version', 'Download microsoft/git installers',
    'Create Git install script', 'Upload microsoft/git installers',
  ]) {
    assert.match(stepBlock('build.yaml', name), /if: steps\.reuse\.outputs\.result != 'true'/)
  }
  for (const file of ['build.yaml', 'functional-tests.yaml', 'upgrade-tests.yaml']) {
    const block = stepBlock(file, 'Skip this job if there is a previous successful run')
    const binding = file === 'build.yaml' ? 'needs.validate.outputs.skip' : 'inputs.skip'
    assert.ok(block.includes(`PRIOR_SUCCESS_URL: \${{ ${binding} }}`), file)
    assert.match(block, /id: skip\b/, file)
  }
})

function fixture(options = {}) {
  const messages = { info: [], warning: [], notice: [], log: [] }
  const outputs = {}
  const runQueries = []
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
          return { data: { ...prior, ...options.reference } }
        },
        listWorkflowRuns: async (query) => {
          runQueries.push(query)
          if (options.listError) throw options.listError
          return { data: { workflow_runs: options.runs ?? [prior] } }
        },
        listJobsForWorkflowRun: async ({ run_id }) => {
          if (options.jobsError) throw options.jobsError
          return { data: { jobs: options.jobs ?? [{ name: 'Validation', id: Number(run_id) * 1000 + 1 }] } }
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
  return { invoke, messages, outputs, runQueries }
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
  assert.equal(state.runQueries[0].event, 'push')
  assert.equal(state.runQueries[0].workflow_id, 1)
  assert.equal(state.messages.info.filter((message) => message.includes(runUrl)).length, 4)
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
    assert.equal(state.messages.warning.length, value ? 4 : 0)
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
    assert.match(state.messages.warning.join('\n'), /incomplete source metadata/)
    assert.equal(state.runQueries.length, 0)
  })
}

test('a candidate URL must identify the listed run', async () => {
  const state = fixture({ prior: { id: 80 } })
  assert.equal(await state.invoke(lookup), '')
  assert.match(state.messages.warning.join('\n'), /Invalid prior-run URL/)
})

function skipAnnotation(url) {
  return [{ message: `Skipping: There already is a successful run: ${url}` }]
}

for (const { name, reason, ...options } of [
  { name: 'missing Validation job', jobs: [], reason: /No 'Validation' job/ },
  { name: 'empty reference', annotations: skipAnnotation(''), reason: /Invalid prior-run URL/ },
  { name: 'undefined reference', annotations: skipAnnotation('undefined'), reason: /Invalid prior-run URL/ },
  { name: 'newline reference', annotations: skipAnnotation(`${runUrl}\n`), reason: /Invalid prior-run URL/ },
  { name: 'job URL reference', annotations: skipAnnotation(`${runUrl}/jobs/1`), reason: /Invalid prior-run URL/ },
  { name: 'reference API failure', annotations: skipAnnotation(runUrl),
    referenceError: new Error('HTTP 502 Bad Gateway'), reason: /HTTP 502/ },
  { name: 'failed referenced run', annotations: skipAnnotation(runUrl),
    reference: { conclusion: 'failure' }, reason: /no longer usable/ },
  { name: 'incomplete referenced run', annotations: skipAnnotation(runUrl),
    reference: { status: 'in_progress' }, reason: /no longer usable/ },
  { name: 'pull-request reference', annotations: skipAnnotation(runUrl),
    reference: { event: 'pull_request' }, reason: /not a push build/ },
  { name: 'missing reference event', annotations: skipAnnotation(runUrl),
    reference: { event: undefined }, reason: /not a push build/ },
  { name: 'missing reference URL', annotations: skipAnnotation(runUrl),
    reference: { html_url: undefined }, reason: /no longer usable/ },
  { name: 'mismatched reference ID', annotations: skipAnnotation(runUrl),
    reference: { id: 80 }, reason: /no longer usable/ },
  { name: 'mismatched reference URL', annotations: skipAnnotation(runUrl),
    reference: { html_url: runUrl.replace('/90', '/80') }, reason: /no longer usable/ },
  { name: 'cyclic chain', annotations: skipAnnotation(runUrl), reason: /MAX_CHAIN_LENGTH/ },
]) {
  test(`an unverifiable skip chain cannot skip work: ${name}`, async () => {
    const state = fixture(options)
    assert.equal(await state.invoke(lookup), '')
    assert.equal(state.messages.notice.length, 0)
    assert.match([...state.messages.warning, ...state.messages.log].join('\n'), reason)
    assert.ok(!state.messages.warning.some((message) => message.startsWith('Prior-run lookup failed:')))
  })
}

test('a malformed annotation cannot emit a raw workflow command', async () => {
  const state = fixture({ annotations: skipAnnotation(`${runUrl}\n::notice::forged`) })
  assert.equal(await state.invoke(lookup), '')
  assert.ok(!state.messages.log.some((message) => message.includes('\n::notice::')))
})

for (const options of [
  { runs: [
    { id: 90, html_url: 'undefined', head_sha: 'commit', status: 'completed', conclusion: 'success' },
    { id: 80, html_url: runUrl.replace('/90', '/80'), head_sha: 'commit', status: 'completed', conclusion: 'success' },
  ] },
  { annotationsByJob: { 90001: skipAnnotation('undefined') }, runs: [
    { id: 90, html_url: runUrl, head_sha: 'commit', status: 'completed', conclusion: 'success' },
    { id: 80, html_url: runUrl.replace('/90', '/80'), head_sha: 'commit', status: 'completed', conclusion: 'success' },
  ] },
]) {
  test('an unverifiable candidate does not fall back to another prior success', async () => {
    const state = fixture(options)
    assert.equal(await state.invoke(lookup), '')
    assert.match(state.messages.warning.join('\n'), /Invalid prior-run URL/)
    assert.equal(state.messages.notice.length, 0)
  })
}

test('a verified skip chain returns the actual successful run URL', async () => {
  const actualUrl = runUrl.replace('/90', '/80')
  const state = fixture({
    annotationsByJob: { 90001: skipAnnotation(actualUrl) },
    reference: { id: 80, html_url: actualUrl, status: 'completed', conclusion: 'success', event: 'push' },
  })
  assert.equal(await state.invoke(lookup), actualUrl)
  assert.deepEqual(state.messages.notice, [`Skipping: There already is a successful run: ${actualUrl}`])
})
