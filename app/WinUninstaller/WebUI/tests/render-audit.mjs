// Component/accessibility contracts only; SSR cannot prove native window layout.
import { rolldown } from 'rolldown'
import { fileURLToPath } from 'node:url'
import { createRequire } from 'node:module'
import React from 'react'
import { renderToPipeableStream, renderToStaticMarkup } from 'react-dom/server'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { PassThrough } from 'node:stream'
const project = readFileSync(new URL('../../WinUninstaller.csproj', import.meta.url), 'utf8')
const version = project.match(/<Version>([\d.]+)<\/Version>/)[1]
const bundle = await rolldown({
  input: 'audit-entry', platform: 'node', external: ['react', 'react-dom', 'react/jsx-runtime', 'lucide-react'],
  transform: { define: { __APP_VERSION__: JSON.stringify(version), 'import.meta.env.DEV': 'false' } },
  cwd: fileURLToPath(new URL('../', import.meta.url)),
  plugins: [{
    name: 'render-components',
    resolveId(id) {
      if (id === 'audit-entry') return fileURLToPath(new URL('../src/audit-entry.ts', import.meta.url)).replaceAll('\\', '/')
      if (/\.(?:css|png)(?:\?.*)?$/.test(id)) return '\0asset:' + id
    },
    load(id) {
      if (id.startsWith('\0asset:')) return { code: 'export default ' + JSON.stringify(id.slice(7)), moduleType: 'js' }
      if (id.replaceAll('\\', '/').endsWith('/src/audit-entry.ts')) return [
        "export * from './App'", "export { default } from './App'",
        "export { default as HistoryPage } from './components/HistoryPage'",
        "export { default as SettingsDialog } from './components/SettingsDialog'",
        "export { default as SoftwareHealthPage } from './components/SoftwareHealthPage'",
        "export { StartupPage } from './components/StartupPage'",
        "export { default as ErrorBoundary } from './ErrorBoundary'",
        "export { softwareHealthWords } from './software-health-strings'",
        "export { installationWords } from './installation-strings'",
        "export { InstallationPage } from './components/InstallationPage'",
      ].join('\n')
    },
    transform(code, id) {
      if (id.replaceAll('\\', '/').endsWith('/src/App.tsx'))
        return code + '\nexport { words, defaultState, DesktopApp, AppRow, ControlPage, ExtensionsPage, UninstallConfirmation, HistoryScanDialog, ResidualDialog };'
    },
  }],
})
let passed = 0
const run = async () => true
const render = (Component, props) => renderToStaticMarkup(React.createElement(Component, props))
function renderedButtons(Component, props) {
  const buttons = []
  function visit(children) {
    React.Children.forEach(children, element => {
      if (!React.isValidElement(element)) return
      if (element.type === 'button') buttons.push(element.props)
      visit(element.props.children)
    })
  }
  function Capture() {
    const tree = Component(props)
    visit(tree)
    return tree
  }
  render(Capture, {})
  return buttons
}
const check = (name, test) => { test(); passed++; console.log('PASS ' + name) }
const checkAsync = async (name, test) => { await test(); passed++; console.log('PASS ' + name) }
function renderComplete(Component, props) {
  return new Promise((resolve, reject) => {
    const stream = new PassThrough()
    let markup = ''
    let renderError = null
    stream.setEncoding('utf8')
    stream.on('data', chunk => { markup += chunk })
    stream.on('error', reject)
    stream.on('end', () => renderError ? reject(renderError) : resolve(markup))
    let renderer
    const timeout = setTimeout(() => {
      renderer?.abort()
      reject(new Error('Timed out rendering a host page state.'))
    }, 10000)
    stream.on('end', () => clearTimeout(timeout))
    renderer = renderToPipeableStream(React.createElement(Component, props), {
      onAllReady() { renderer.pipe(stream) },
      onShellError(error) { clearTimeout(timeout); reject(error) },
      onError(error) { renderError ||= error },
    })
  })
}
try {
  const { output } = await bundle.generate({ format: 'cjs', exports: 'named', codeSplitting: false })
  const loaded = { exports: {} }
  Function('exports', 'module', 'require', output[0].code)(loaded.exports, loaded, createRequire(import.meta.url))
  const ui = loaded.exports
  const { HistoryPage, SettingsDialog, InstallationPage, installationWords, SoftwareHealthPage, softwareHealthWords, DesktopApp } = ui
  check('Software Health translations cover each C# scanner section exactly once', () => {
    const scanner = readFileSync(new URL('../../Services/SoftwareHealthScan.cs', import.meta.url), 'utf8')
    const scannerSections = [...scanner.matchAll(/^\s*Run\("([^"]+)"/gm)].map(match => match[1]).sort()
    assert.equal(scannerSections.length, 9)
    assert.equal(new Set(scannerSections).size, scannerSections.length)
    for (const language of ['en', 'ar']) {
      assert.deepEqual(Object.keys(softwareHealthWords[language].sections).sort(), scannerSections)
    }
  })
  const renderHostPage = async state => renderComplete(DesktopApp, { host: {
    state, act: run, setToast() {}, setToastIsError() {}, sharedDetailsId: '', toast: '', toastIsError: false,
  } })
  check('Software Health lazy loading shows a nonempty status instead of an empty page', () => {
    const state = structuredClone(ui.defaultState)
    state.page = 'software-health'
    state.healthPage = { state: 'Idle', cancelRequested: false, results: [] }
    const html = render(DesktopApp, { host: {
      state, act: run, setToast() {}, setToastIsError() {}, sharedDetailsId: '', toast: '', toastIsError: false,
    } })
    assert.ok(html.includes(`<div role="status">${ui.words.en.softwareHealth}</div>`))
  })
  await checkAsync('C# Startup and Software Health page states render in English and Arabic', async () => {
    for (const language of ['en', 'ar']) {
      const state = structuredClone(ui.defaultState)
      state.language = language
      state.direction = language === 'ar' ? 'rtl' : 'ltr'
      state.page = 'startup'
      state.activeSidebarItem = 'StartupApps'
      state.startupPage = { loading: false, scanned: true, failed: false, failedSources: 0, snapshotId: 'render-fixture', items: [
        { id: 'render-fixture-item', name: 'Render Fixture Startup', source: 'Run', scope: 'User', location: 'HKCU\\Software\\Run', executable: 'C:\\Fixture\\app.exe', status: 'Enabled', changeToken: 'render-only', icon: null },
      ] }
      let html = await renderHostPage(state)
      assert.ok(html.includes('data-page="startup"'))
      assert.ok(html.includes(ui.words[language].startup.title))
      assert.ok(html.includes('Render Fixture Startup'))
      assert.ok(html.includes('startup-table'))

      state.page = 'software-health'
      state.activeSidebarItem = 'SoftwareHealth'
      state.healthPage = { state: 'Done', cancelRequested: false, results: [] }
      html = await renderHostPage(state)
      assert.ok(html.includes('data-page="software-health"'))
      assert.ok(html.includes(softwareHealthWords[language].title))
      assert.equal((html.match(/data-health-section=/g) || []).length, 9)
    }
  })
  await checkAsync('Every page in the C# State.page contract renders a nonempty main view', async () => {
    for (const page of ['apps', 'history', 'extensions', 'control', 'startup', 'install-monitor', 'software-health']) {
      const state = structuredClone(ui.defaultState)
      state.page = page
      if (page === 'startup') state.startupPage = { loading: false, scanned: false, failed: false, failedSources: 0, items: [] }
      if (page === 'software-health') state.healthPage = { state: 'Idle', cancelRequested: false, results: [] }
      if (page === 'install-monitor') state.installationPage = { busy: false, finishing: false, reports: [] }
      const html = await renderHostPage(state)
      const main = html.match(/<main[^>]*>([\s\S]*?)<\/main>/)
      assert.ok(main && main[1].trim(), `The ${page} route rendered an empty main view.`)
    }
  })
  check('Render failure boundary exposes a keyboard action and bilingual alert surface', () => {
    const Boundary = ui.ErrorBoundary
    const boundary = new Boundary({ children: React.createElement('span', null, 'normal') })
    boundary.state = Boundary.getDerivedStateFromError(new Error('owned render fixture'))
    const html = render(() => boundary.render(), {})
    assert.match(html, /role="alert"/)
    assert.match(html, /type="button"/)
    assert.ok(html.includes('Reload interface'))
  })
  check('Arabic and English expose the same translation keys', () => {
    assert.deepEqual(Object.keys(ui.words.ar).sort(), Object.keys(ui.words.en).sort())
    assert.deepEqual(Object.keys(ui.words.ar.unregistered).sort(), Object.keys(ui.words.en.unregistered).sort())
    assert.deepEqual(Object.keys(ui.words.ar.startup).sort(), Object.keys(ui.words.en.startup).sort())
    assert.deepEqual(Object.keys(ui.words.ar.control).sort(), Object.keys(ui.words.en.control).sort())
  })
  for (const language of ['ar', 'en']) {
    const lang = ui.words[language]
    check(language + ': Windows catalog separates incomplete, failed, and empty inventories', () => {
      const original = { ...ui.defaultState }
      try {
        for (const [state, label] of [['Partial', lang.inventoryPartial], ['Failed', lang.inventoryFailed]]) {
          Object.assign(ui.defaultState, {
            language, direction: language === 'ar' ? 'rtl' : 'ltr', page: 'apps', activeSidebarItem: 'WindowsApps',
            appsPage: { ...original.appsPage, category: 'WindowsApps', items: [], hasConfirmedInventory: true, isLoading: false,
              windowsInventoryState: state, windowsInventoryError: 'MSIX/AppX' }
          })
          const html = render(ui.default, {})
          assert.ok(html.includes(label) && html.includes('role="alert"') && !html.includes(lang.emptyApps) && !html.includes(lang.inventoryTitle))
        }
        Object.assign(ui.defaultState, {
          language, direction: language === 'ar' ? 'rtl' : 'ltr', page: 'apps', activeSidebarItem: 'WindowsApps',
          appsPage: { ...original.appsPage, category: 'WindowsApps', items: [], hasConfirmedInventory: true, isLoading: false,
            windowsInventoryState: 'Loaded', windowsInventoryError: '' }
        })
        assert.ok(render(ui.default, {}).includes(lang.emptyApps))
      } finally { Object.assign(ui.defaultState, original) }
    })
    check(language + ': restore decision replaces the running controls and exposes three distinct decisions', () => {
      const html = render(ui.ProgressDialog, { lang, run, op: { isRunning: true, restorePromptId: 'request', restoreReason: 'RateLimit', results: [], logs: [] } })
      assert.ok(html.includes('role="alertdialog"') && html.includes('RateLimit') && html.includes(lang.cancel) && html.includes(lang.retry))
      assert.equal((html.match(/<button/g) || []).length, 3)
      const calls = []
      const actions = renderedButtons(ui.ProgressDialog, { lang, run: (...args) => calls.push(args),
        op: { isRunning: true, restorePromptId: 'request', restoreReason: 'RateLimit', results: [], logs: [] } })
      actions.forEach(button => button.onClick())
      assert.deepEqual(calls, ['Cancel', 'Retry', 'Continue'].map(choice => ['resolveRestore', { promptId: 'request', choice }]))
    })
    check(language + ': uncertain protection exposes only cancel and a status check for the same request', () => {
      const calls = []
      const actions = renderedButtons(ui.ProgressDialog, { lang, run: (...args) => calls.push(args),
        op: { isRunning: true, restorePromptId: 'slow', restoreUnresolved: true, results: [], logs: [] } })
      assert.equal(actions.length, 2)
      actions.forEach(button => button.onClick())
      assert.deepEqual(calls, ['Cancel', 'Retry'].map(choice => ['resolveRestore', { promptId: 'slow', choice }]))
    })
    check(language + ': history scan cancel sends the current identity and disables during cancellation', () => {
      const calls = []
      const props = { lang, run: (...args) => calls.push(args), residual: { historyScanId: 'active' } }
      const [cancel] = renderedButtons(ui.HistoryScanDialog, props)
      cancel.onClick()
      assert.deepEqual(calls, [['cancelHistoryScan', { scanId: 'active' }]])
      assert.equal(renderedButtons(ui.HistoryScanDialog, { ...props, residual: { ...props.residual, historyScanStopping: true } })[0].disabled, true)
    })
    check(language + ': a failed refresh shows the last complete inventory stamp and disables CSV export in Control Center', () => {
      const original = { ...ui.defaultState }
      try {
        const stamp = '2026-11-23 01:02:03 +03:00'
        const appsPage = { ...original.appsPage, isLoading: false, hasConfirmedInventory: true,
          inventoryState: 'Failed', canExportInventory: false, inventoryExportNotice: stamp }
        Object.assign(ui.defaultState, { language, direction: language === 'ar' ? 'rtl' : 'ltr', appsPage })
        const appsHtml = render(ui.default, {})
        assert.ok(appsHtml.includes(stamp))
        const controlHtml = render(ui.ControlPage, {
          lang, run, page: { historyCount: 0, historyIncludesTests: false }, inventory: appsPage,
          scope: { title: lang.allPrograms, search: '', count: 0, ready: true },
        })
        assert.match(controlHtml, new RegExp(`<button[^>]*disabled=""[^>]*>${lang.control.export}<\\/button>`))
      } finally { Object.assign(ui.defaultState, original) }
    })
    check(language + ': confirmed removal reports whether a residual scan occurred', () => {
      const app = { id: 'owned', name: 'Example' }
      const html = render(ui.ProgressDialog, { lang, run, op: { isRunning: false, state: 'Succeeded', total: 1, successful: 1,
        queueItems: [{ state: 'Completed', app }], results: [], logs: [] } })
      assert.ok(html.includes(language === 'ar' ? 'لم يُجرَ الفحص' : 'Not scanned'))
      assert.doesNotMatch(html, /class="simple-result-list"[^>]*hidden/)
      const confirm = render(ui.UninstallConfirmation, { items: [app], lang, protectDefault: false })
      assert.equal((confirm.match(/type="checkbox"[^>]*checked=""/g) || []).length, 1)
      assert.ok(confirm.includes(lang.scanAfterShort))
    })
    check(language + ': failed history exposes details, an observed zero exit and the existing operation log', () => {
      const row = { id: 9, name: 'Example', date: '2026-11-22', status: 'Failed', outcome: 'Failed', exitCode: 0,
        notes: 'Failure evidence', residualStatus: '', canRescan: false, hasAppxLog: true }
      const html = render(HistoryPage, { page: { records: [row], details: row }, lang, run })
      assert.ok(html.includes(lang.details + ' · Example') && html.includes(lang.openAppxLog) && html.includes(row.notes) && html.includes(lang.exitCodeLabel))
    })
    check(language + ': Software Health keeps nine sections and separates incomplete coverage from findings', () => {
      const health = softwareHealthWords[language]
      const page = { state: 'Cancelled', results: [{ key: 'outdated', state: 'LocalVersions', checked: 2, count: 1,
        findings: [{ name: 'Owned app', evidence: '1.0 → 2.0', reason: 'ParallelVersion' }] }] }
      const html = render(SoftwareHealthPage, { page, language, run })
      assert.equal((html.match(/data-health-section=/g) ?? []).length, 9)
      assert.ok(html.includes(health.cancelled) && html.includes(health.reasons.ParallelVersion))
      assert.match(html, /data-health-state="LocalVersions"/)
      assert.match(html, /data-health-state="Cancelled"/)
      assert.doesNotMatch(html, /data-health-state="Clear"/)
    })
    const protection = JSON.parse(readFileSync(new URL(`../../Resources/Strings.${language}.json`, import.meta.url), 'utf8').replace(/^\uFEFF/, ''))
    check(language + ': Software Health offers a forced review only for a host-evaluated orphan', () => {
      const page = { state: 'Done', results: [{ key: 'stubborn', state: 'Findings', checked: 2, count: 2,
        findings: [{ name: 'Missing app', evidence: 'HKCU\\Missing', reason: 'MissingUninstallCommand', appId: 'owned' },
          { name: 'Unknown app', evidence: 'HKLM\\Unknown', reason: 'MissingExecutable' }] }] }
      const html = render(SoftwareHealthPage, { page, language, run })
      const review = language === 'ar' ? 'مراجعة الإزالة الإجبارية' : 'Review forced removal'
      assert.equal(html.split(review).length, 2)
      assert.ok(html.includes(softwareHealthWords[language].manage.stubborn))
    })
    check(language + ': queue protection settings show the opt-in and recovery limitation', () => {
      const html = render(SettingsDialog, { lang, run, state: { language, queueProtectionSettings: {
        enabled: true, label: protection.protectionSetting, hint: protection.protectionHint } } })
      assert.match(html, /type="checkbox"[^>]*checked=""/)
      assert.ok(html.includes(protection.protectionHint))
      assert.match(html, /role="dialog"/)
      assert.match(html, /aria-modal="true"/)
      assert.match(html, /tabindex="-1"/)
    })
    check(language + ': protection preparation and warning are visible in the queue', () => {
      const op = { total: 1, successful: 1, state: 'Succeeded', protectionWarning: protection.protectionWarning,
        protectionStage: protection.protectionPreparing, canOpenSystemRestore: true, openSystemRestore: protection.protectionOpenSystemRestore }
      const running = render(ui.ProgressDialog, { lang, run, op: { ...op, isRunning: true, preparingProtection: true } })
      assert.ok(running.includes(protection.protectionPreparing))
      assert.ok(!running.includes(protection.protectionOpenSystemRestore))
      const done = render(ui.ProgressDialog, { lang, run, op: { ...op, isRunning: false } })
      assert.ok(done.includes(protection.protectionWarning))
      assert.match(done, /data-outcome="Succeeded"/)
    })
    check(language + ': History separates the restore-point result from registry backup details', () => {
      const record = { id: 1, outcome: 'QueueProtection', name: protection.outcomeQueueProtection, status: protection.protectionFailed,
        date: '2026-01-01 01:02:03', residualStatus: protection.protectionExportCounts, notes: 'Owned fixture 0001.reg' }
      const html = render(HistoryPage, { lang, run, onClear: () => {}, page: { records: [record], details: record,
        restorePointLabel: protection.protectionRestorePoint, registryBackupLabel: protection.protectionRegistryBackup } })
      assert.ok(html.includes(record.status) && html.includes(record.notes) && html.includes(protection.protectionRegistryBackup))
      assert.match(html, /data-outcome="QueueProtection"/)
    })
    check(language + ': a peer already removed by the previous item is skipped, without a false failed row or successful removal', () => {
      const html=render(ui.ProgressDialog,{lang,run,op:{isRunning:false,state:'CompletedWithSkips',operationState:'Completed',app:{id:'peer',name:'Owned already-absent peer'},total:2,processed:1,failed:0,successful:1,skipped:1,results:[{},{}],queueItems:[{app:{id:'parent',name:'Owned parent'},state:'Completed'},{app:{id:'peer',name:'Owned already-absent peer'},state:'NotInstalled',message:'The installation registration is already absent.'}]}})
      assert.ok(html.includes(lang.stages.NotInstalled))
      assert.match(html,/data-state="NotInstalled"/)
      assert.doesNotMatch(html,/data-state="Failed"/)
      assert.match(html,/data-outcome="(?:CompletedWithSkips|PartialFailure)"/)
      assert.ok(html.includes(language === 'ar' ? 'تمت إزالة 1 من 2' : 'Removed 1 of 2'))
      assert.doesNotMatch(html,/stop-queue/)
    })
    check(language + ': a previous failed application retains its visible cause after the selected next app succeeds', () => {
      const html=render(ui.ProgressDialog,{lang,run,op:{isRunning:false,state:'PartialFailure',operationState:'Failed',app:{id:'next',name:'Owned next'},failureCode:'None',total:2,processed:2,failed:1,successful:1,skipped:0,results:[{},{}],queueItems:[{app:{id:'riot',name:'Owned refusal'},state:'Failed',message:'Riot Client cannot be removed while Riot games remain installed.\nVendorDependenciesInstalled\nExit code: 0'},{app:{id:'next',name:'Owned next'},state:'Completed'}]}})
      assert.match(html,/ud-diag/)
      assert.ok(html.includes(language==='ar' ? 'لا يمكن إزالة Riot Client ما دامت ألعاب Riot مثبتة.' : 'Riot Client cannot be removed while Riot games remain installed.'))
      assert.match(html,/data-state="Completed"/)
    })
    check(language + ': completed queue distinguishes a failed program from skipped programs', () => {
      const html = render(ui.ProgressDialog, {lang,run,op:{isRunning:false,state:'PartialFailure',operationState:'Cancelled',app:{id:'owned',name:'Owned failure'},total:3,processed:1,successful:0,failed:1,skipped:2,queueItems:[{app:{id:'owned',name:'Owned failure'},state:'Failed'},{app:{id:'skip',name:'Owned skipped'},state:'Cancelled'}]}})
      assert.match(html,/data-state="Failed"/)
      assert.match(html,/data-state="Cancelled"/)
      assert.ok(html.includes(lang.stages.Failed))
    })
    check(language + ': vendor dependency refusal is visible before opening diagnostics', () => {
      const html=render(ui.ProgressDialog,{lang,run,op:{isRunning:false,state:'PartialFailure',failureCode:'VendorDependenciesInstalled',total:2,processed:1,failed:1,skipped:1,successful:0,queueItems:[],results:[{state:'Failed',app:{id:'owned',name:'Owned refusal'},message:'Riot Client cannot be removed while Riot games remain installed.'},{state:'Skipped',app:{id:'skip',name:'Owned not started'}}]}})
      assert.ok(html.includes(language === 'ar' ? 'لا يمكن إزالة Riot Client ما دامت ألعاب Riot مثبتة.' : 'Riot Client cannot be removed while Riot games remain installed.'))
      assert.match(html,/data-outcome="(?:CompletedWithSkips|PartialFailure)"/)
      assert.doesNotMatch(html,/stop-queue/)
    })
    check(language + ': protected registrations stay visible but cannot be selected or uninstalled', () => {
      const app = { id: 'owned-protected', name: 'Owned protected fixture', canUninstall: false }
      const html = render(ui.AppRow, { app, lang, run })
      assert.match(html, /type="checkbox"[^>]*disabled=""/)
      assert.doesNotMatch(html, /class="icon-action-button trash"/)
      assert.ok(html.includes(`${lang.windowsAppsSettings}: ${app.name}`))
      assert.ok(html.includes(lang.removalBlocked) && html.includes(lang.removalBlockedReason))
      assert.doesNotMatch(render(ui.AppRow, { app: { ...app, canUninstall: true }, lang, run }), /disabled=""/)
    })
    check(language + ': Windows apps excludes protected packages from selection and uninstall', () => {
      const blocked = { id: 'protected', name: 'Protected app', source: 'MSIX', isBuiltIn: true, canUninstall: false, selected: true }
      const removable = { id: 'removable', name: 'Removable app', source: 'MSIX', canUninstall: true, selected: true }
      const original = { ...ui.defaultState }
      try {
        Object.assign(ui.defaultState, {
          language, direction: language === 'ar' ? 'rtl' : 'ltr', page: 'apps', activeSidebarItem: 'WindowsApps',
          appsPage: { ...original.appsPage, category: 'WindowsApps', hasConfirmedInventory: true, isLoading: false,
            items: [blocked, removable], filtered: 2, selected: 1 }
        })
        const html = render(ui.default, {})
        assert.match(html, /aria-label="[^"]*Protected app"[^>]*disabled=""/)
        assert.ok(html.includes(lang.removalBlockedReason))
        assert.match(html, /class="program-selection-actions is-active"[^]*?<b>1<\/b>/)
        assert.doesNotMatch(render(ui.AppRow, { app: { ...blocked, canUninstall: true }, lang, run }), /disabled=""/)
      } finally { Object.assign(ui.defaultState, original) }
    })
    check(language + ': Windows Installer retry status and observed exit appear in the compact workflow', () => {
      const app = { id: 'owned-msi', name: 'Owned MSI fixture' }
      const op = { isRunning: true, total: 1, app, operationState: 'WaitingForMsiRetry',
        queueItems: [{ app, state: 'WaitingForMsiRetry' }] }
      assert.ok(render(ui.ProgressDialog, { lang, run, op }).includes(lang.stages.WaitingForMsiRetry))
      const finished = render(ui.ProgressDialog, { lang, run, op: { ...op, isRunning: false,
        operationState: 'Failed', failed: 1, queueItems: [], results: [{ app, state: 'Failed',
          message: 'Windows Installer failed to remove this program.', failureCode: 'MsiInstallFailure', exitCode: 1603 }] } })
      assert.match(finished, /<bdi dir="ltr">1603<\/bdi>/)
      assert.ok(finished.includes(language === 'ar' ? 'تعذّر على Windows Installer إزالة هذا البرنامج.' : 'Windows Installer failed to remove this program.'))
    })
    check(language + ': running residual maintenance freezes selection and duplicate cleanup actions', () => {
      const html=render(ui.ResidualDialog,{lang,labels:{},run,op:{successful:1},residual:{cleaning:true,deleteStopRequested:true,deleteCurrentPath:'C:\\Owned\\Fixture.bin',
        groups:[{app:{id:'owned',name:'Owned fixture'},offset:0,count:1,status:lang.results}],
        items:[{index:0,title:'Fixture.bin',path:'C:\\Owned\\Fixture.bin',canClean:true,selected:true}]}})
      assert.match(html,/type="checkbox"[^>]*disabled=""/)
      assert.match(html,/class="button residual-danger" disabled=""/)
      assert.match(html,/class="button quiet" disabled=""/)
      assert.match(html, /<bdi dir="ltr"[^>]*>C:\\Owned\\Fixture.bin<\/bdi>/)
      assert.match(html, new RegExp(`dir="${language === 'ar' ? 'rtl' : 'ltr'}"`))
      assert.ok(!html.includes(lang.residualDeleteConfirm))
    })
    check(language + ': empty residual review explains why there is nothing to select', () => {
      const html = render(ui.ResidualDialog, { lang, run, residual: {
        groups: [{ app: { id: 'cross-device', name: 'Cross Device' }, offset: 0, count: 0,
          status: lang.noLeftovers }], items: [],
      } })
      assert.ok(html.includes('Cross Device') && html.includes(lang.noLeftovers))
      assert.ok(html.includes(lang.residualNothingToDelete) && html.includes(lang.close))
      assert.doesNotMatch(html, /type="checkbox"/)
      assert.match(html, /class="button residual-danger" disabled=""/)
    })
    check(language + ': leftover selection counts only eligible items and leaves review-only rows visible', () => {
      const file = { index: 0, title: 'owned.bin', path: 'C:\\Owned\\owned.bin', kind: 'File', canClean: true, selected: false }
      const informational = { index: 1, title: 'Shared service', path: 'HKLM\\Shared', kind: 'Service', canClean: false, selected: true,
        evidence: language === 'ar' ? 'مشترك' : 'Shared evidence' }
      const group = { app: { id: 'owned', name: 'Owned fixture' }, offset: 0, count: 2, status: '' }
      const mixed = render(ui.ResidualDialog, { lang, run, residual: { items: [file, informational], groups: [group] } })
      assert.ok(!mixed.includes(lang.residualSelectAll) && mixed.includes(lang.residualReviewOnly) && mixed.includes(informational.evidence))
      assert.match(mixed, /<bdi dir="ltr">0\/1<\/bdi>/)
      assert.equal((mixed.match(/type="checkbox"/g) || []).length, 1)
      assert.match(mixed, /class="button residual-danger" disabled=""/)

      const multiple = render(ui.ResidualDialog, { lang, run, residual: {
        items: [file, { ...file, index: 1, path: 'C:\\Owned\\second.bin' }, { ...informational, index: 2 }],
        groups: [{ ...group, count: 3 }]
      } })
      assert.ok(multiple.includes(lang.residualSelectAll))
      assert.equal((multiple.match(/type="checkbox"/g) || []).length, 5)
      const personal = render(ui.ResidualDialog, { lang, run, residual: {
        items: [{ ...file, canSelectInBulk: false }, { ...file, index: 1, canSelectInBulk: false }],
        groups: [group]
      } })
      assert.ok(!personal.includes(lang.residualSelectAll))
      assert.equal((personal.match(/type="checkbox"/g) || []).length, 2)

      const selected = render(ui.ResidualDialog, { lang, run, residual: { items: [{ ...file, selected: true }, informational], groups: [group] } })
      assert.match(selected, /<bdi dir="ltr">1\/1<\/bdi>/)
      assert.doesNotMatch(selected, /class="button residual-danger" disabled=""/)

      const reviewOnly = render(ui.ResidualDialog, { lang, run, residual: { items: [informational], groups: [{ ...group, count: 1 }] } })
      assert.ok(reviewOnly.includes('HKLM\\Shared') && reviewOnly.includes(lang.residualNothingToDelete))
      assert.doesNotMatch(reviewOnly, /type="checkbox"/)
      assert.match(reviewOnly, /class="button residual-danger" disabled=""/)
    })
    check(language + ': forced registration review shows its evidence without implying an uninstall already ran', () => {
      const app = { id: 'owned', name: 'Owned fixture' }
      const notice = language === 'ar' ? 'مجلد التطبيق مفقود' : 'The application folder is missing'
      const html = render(ui.ResidualDialog, { lang, run, residual: { notice, items: [{ index: 0, title: 'Registry',
        path: 'HKCU\\Fixture', kind: 'RegistryKey', canClean: true, selected: false }], groups: [{ app, offset: 0, count: 1 }] } })
      assert.ok(html.includes(notice))
      assert.doesNotMatch(html, /Uninstallation completed|اكتملت الإزالة/)
      assert.match(html, /class="button residual-danger" disabled=""/)
    })
    check(language + ': live process evidence and cancel-wait are shown while an uninstaller is running', () => {
      const stage = language === 'ar' ? 'العامل ما زال يعمل (PID 137)' : 'Worker still running (PID 137)'
      const cancelCurrentLabel = language === 'ar' ? 'إلغاء الانتظار' : 'Cancel waiting'
      const app = { id: 'fixture', name: 'Owned fixture' }
      const html = render(ui.ProgressDialog, { lang, run, op: { isRunning:true, state:'Running', operationState:'AwaitingCompletion',
        total:1, processed:0, app, stage, cancelCurrentLabel, canCancelCurrent:true, results:[], queueItems:[] } })
      assert.ok(html.includes(stage) && html.includes(cancelCurrentLabel))
    })
    check(language + ': active queue draws measured progress and scanning hides the ring', () => {
      const app = { id: 'owned', name: 'Owned fixture' }
      const op = { isRunning:true,state:'Running',total:4,processed:1,app,results:[],queueItems:[{app,state:'Running'}] }
      const running = render(ui.ProgressDialog, {lang,run,op})
      assert.match(running, /ud-phase/)
      assert.match(running, /aria-valuenow="25"/)
      assert.equal((running.match(/role="progressbar"/g) || []).length, 1)
      assert.doesNotMatch(running, /batch-counters/)
      const scanning = render(ui.ProgressDialog, {lang,run,op:{...op,operationState:'ScanningResiduals',residual:{scannedLocations:7}}})
      assert.ok(scanning.includes(lang.scanLeftovers))
      assert.doesNotMatch(scanning, /aria-valuenow=/)
      assert.doesNotMatch(scanning, /stop-queue"[^>]*disabled=""/)
      assert.ok(scanning.includes(language === 'ar' ? 'إلغاء الفحص' : 'Cancel scan'))
    })
    check(language + ': empty cleanup stays in queue results without a delete action', () => {
      const folder = protection.residualFolderNotRecorded
      const html = render(ui.ProgressDialog, {lang, run, op:{isRunning:false,state:'Succeeded',total:1,processed:1,
        successful:1,results:[],queueItems:[],residual:{foundSelectable:false,scannedLocations:7,
          summary:[{id:'scope',name:'Owned scope fixture',status:lang.noLeftovers,folder}]}}})
      assert.match(html, /data-outcome="Succeeded"/)
      assert.doesNotMatch(html, /residual-danger|reference-result-metrics/)
    })
    check(language + ': unregistered review requires explicit consent and isolates its exact LTR scope', () => {
      const html = render(ui.UnregisteredDialog, {lang,run,review:{state:'Review',planId:'owned-review',root:'C:\\Owned\\App',target:'C:\\Owned\\App\\Owned.exe',count:1,bytes:1024,files:[{path:'Owned.exe',bytes:1024}]}})
      assert.match(html,/data-testid="unregistered-confirm"[^>]*disabled=""/)
      assert.match(html,/<bdi dir="ltr">C:\\Owned\\App<\/bdi>/)
      assert.ok(html.includes(lang.unregistered.explanation))
      assert.doesNotMatch(html,/data-testid="unregistered-undo"/)
    })
    check(language + ': completed permanent deletion has no restore or further delete action', () => {
      const html = render(ui.UnregisteredDialog, {lang,run,review:{state:'Deleted',planId:'owned-review',root:'C:\\Owned\\App',count:1,deletedFiles:1,files:[]}})
      assert.doesNotMatch(html,/data-testid="unregistered-undo"/)
      assert.doesNotMatch(html,/data-testid="unregistered-confirm"/)
      assert.ok(html.includes(lang.unregistered.deleted))
      assert.ok(html.includes(lang.unregistered.historyNote))
    })
    check(language + ': incomplete deletion retains accurate counts and requires consent for retry', () => {
      const html=render(ui.UnregisteredDialog,{lang,run,review:{state:'DeleteIncomplete',planId:'owned-review',count:4,deletedFiles:1,remainingFiles:3,canRetryDelete:true,files:[]}})
      assert.match(html,/data-testid="unregistered-retry-delete"[^>]*disabled=""/)
      assert.match(html,/<bdi dir="ltr">1\/4<\/bdi>/)
      assert.ok(html.includes(lang.unregistered.incomplete))
      assert.doesNotMatch(html,/data-testid="unregistered-undo"/)
    })
    check(language + ': unsupported unregistered layouts cannot trigger a file operation', () => {
      const html = render(ui.UnregisteredDialog, {lang,run,review:{state:'Unsupported',error:'UnregisteredApp:MixedData'}})
      assert.doesNotMatch(html,/data-testid="unregistered-confirm"|data-testid="unregistered-undo"/)
      assert.match(html,/role="alert"/)
    })
    check(language + ': prior stored application copy is explicitly identified before permanent deletion', () => {
      const html=render(ui.UnregisteredDialog,{lang,run,review:{state:'Review',fromBackup:true,planId:'owned-review',count:4,files:[]}})
      assert.ok(html.includes(lang.unregistered.storedNotice))
      assert.ok(html.includes(lang.unregistered.consent))
      assert.doesNotMatch(html,/data-testid="unregistered-undo"/)
    })
    check(language + ': settings expose language and the saved motion preference', () => {
      const html = render(SettingsDialog, { state: { language, reduceMotion: true }, lang, run })
      assert.match(html, /type="checkbox"[^>]*checked=""/)
      assert.ok(html.includes(protection.reduceMotion))
      assert.match(html, /English/); assert.match(html, /العربية/)
    })
    check(language + ': settings offer the translated product website action', () => {
      const html = render(SettingsDialog, { state: { language }, lang, run })
      assert.ok(html.includes(lang.productWebsite))
      assert.match(html, /<button[^>]*class="button quiet"/)
      assert.doesNotMatch(html, /https?:\/\/example|target="_self"/)
    })
    check(language + ': settings offer restoration without the Tools page', () => {
      const html = render(SettingsDialog, { state: { language }, lang, run })
      assert.ok(html.includes(lang.pendingDeletionTitle) && html.includes(lang.pendingDeletionDescription))
      const calls = []
      const actions = renderedButtons(SettingsDialog, { state: { language }, lang, run: (...args) => calls.push(args) })
      actions.find(button => button.title === lang.pendingDeletionDescription).onClick()
      assert.deepEqual(calls, [['reviewPendingDeletion']])
      const restoreButton = (html.match(/<button[^>]*>[\s\S]*?<\/button>/g) || [])
        .find(button => button.includes(lang.restoreLeftoverBackup))
      assert.match(restoreButton || '', /^<button type="button" class="button quiet"/)
    })
    check(language + ': current sidebar includes restored page links and Programs layout stays unchanged', () => {
      const original = { ...ui.defaultState }
      try {
        Object.assign(ui.defaultState, { language, direction: language === 'ar' ? 'rtl' : 'ltr',
          appsPage: { ...original.appsPage, hasConfirmedInventory: true, total: 10, filtered: 10, recent: 2, large: 3, windowsApps: 1, thirdPartyApps: 4 } })
        const html = render(ui.default, {})
        const sidebar = html.slice(0, html.indexOf('<main'))
        const main = html.slice(html.indexOf('<main'))
        assert.match(sidebar, /class="sidebar"/)
        assert.doesNotMatch(sidebar, /workspace-sidebar|workspace-nav-button/)
        for (const label of [lang.programs, lang.allPrograms, lang.recentlyInstalled, lang.largePrograms,
          lang.browserExtensions, lang.windowsApps, lang.builtinWindowsApps, lang.thirdPartyApps,
          lang.startup.title, installationWords[language].title, lang.browserExtensions, lang.softwareHealth,
          lang.controlCenter, lang.uninstallHistory, lang.settings]) {
          assert.ok(sidebar.includes(label), 'Missing sidebar label: ' + label)
        }
        assert.match(main, /class="page-header"/)
        assert.doesNotMatch(main, /workspace-page-header|catalog-tabs|workspace-selection/)
        assert.ok(!main.includes(lang.reviewProgramFile))
        const selectionPos = main.indexOf('class="program-selection-actions')
        const surfacePos = main.indexOf('class="apps-surface"')
        const toolbarPos = main.indexOf('class="toolbar"')
        const headPos = main.indexOf('class="table-head"')
        assert.ok(selectionPos > 0 && surfacePos > selectionPos && toolbarPos > surfacePos && headPos > toolbarPos)
        assert.doesNotMatch(main, /bulk-bar-slot|bulk-bar-top/)
        assert.equal((main.match(/type="checkbox"/g) || []).length, 1)
        assert.equal((main.match(/class="sort-button /g) || []).length, 3)
        assert.equal((main.match(/class="button quiet refresh-button" aria-label=/g) || []).length, 1)
        assert.doesNotMatch(main, />CSV<\/button>/)
      } finally { Object.assign(ui.defaultState, original) }
    })
    check(language + ': bulk selection actions stay in the fixed-height header and are hidden without selection', () => {
      const original = { ...ui.defaultState }
      const base = { ...original.appsPage, category: 'All', hasConfirmedInventory: true, isLoading: false, filtered: 2 }
      try {
        Object.assign(ui.defaultState, { language, direction: language === 'ar' ? 'rtl' : 'ltr', page: 'apps', activeSidebarItem: 'AllApps',
          appsPage: { ...base, selected: 0, items: [
            { id: 'one', name: 'One', publisher: 'Vendor', selected: false, canUninstall: true },
            { id: 'two', name: 'Two', publisher: 'Vendor', selected: false, canUninstall: true }
          ] } })
        const empty = render(ui.default, {})
        assert.match(empty, /class="program-selection-actions " aria-hidden="true" inert=""/)
        assert.doesNotMatch(empty, /program-selection-actions is-active/)
        assert.doesNotMatch(empty, /bulk-bar-slot|bulk-bar-top/)
        const emptyOrder = ['class="program-selection-actions', 'class="apps-surface"', 'class="toolbar"', 'class="table-head"'].map(token => empty.indexOf(token))
        assert.ok(emptyOrder[0] > 0 && emptyOrder[1] > emptyOrder[0] && emptyOrder[2] > emptyOrder[1] && emptyOrder[3] > emptyOrder[2])
        Object.assign(ui.defaultState, { appsPage: { ...base, selected: 2, items: [
          { id: 'one', name: 'One', publisher: 'Vendor', selected: true, canUninstall: true },
          { id: 'two', name: 'Two', publisher: 'Vendor', selected: true, canUninstall: true }
        ] } })
        const selected = render(ui.default, {})
        assert.ok(selected.includes(`<b>2</b>`) && selected.includes(`${lang.selectedCount}`) && selected.includes(`${lang.uninstall} (2)`))
        assert.match(selected, /class="program-selection-actions is-active"/)
        assert.doesNotMatch(selected, /class="program-selection-actions is-active" aria-hidden=/)
        const selectedOrder = ['class="program-selection-actions is-active"', 'class="apps-surface"', 'class="toolbar"', 'class="table-head"'].map(token => selected.indexOf(token))
        assert.ok(selectedOrder[0] > 0 && selectedOrder[1] > selectedOrder[0] && selectedOrder[2] > selectedOrder[1] && selectedOrder[3] > selectedOrder[2])
      } finally { Object.assign(ui.defaultState, original) }
    })
    check(language + ': installation monitoring separates observations from linked evidence and exposes the finish state', () => {
      const monitor = installationWords[language]
      const active = { id: 'owned', root: 'C:\\Owned', state: 'Monitoring', issues: [], count: 3, baselineFiles: 1, baselineKeys: 0, changes: [
        { kind: 'FileEvent', change: 'Created', path: 'C:\\Owned\\background.txt', phase: 'During', association: 'Observed' },
        { kind: 'File', change: 'Created', path: 'C:\\Owned\\Program.exe', phase: 'After', association: 'RegistrationLinked' },
        { kind: 'SystemArtifact', change: 'Created', path: 'HKLM\\Services\\Owned', phase: 'During', association: 'Observed', evidence: 'ServiceEventLog', artifactLabel: protection.monitorArtifactService },
      ] }
      const html = render(InstallationPage, { page: { busy: true, active, reports: [] }, language, run })
      assert.ok(html.includes(monitor.states.Monitoring) && html.includes(monitor.observed) && html.includes(monitor.linked))
      assert.ok(html.includes(monitor.evidence.ServiceEventLog) && html.includes(protection.monitorArtifactService))
      assert.ok(html.includes(monitor.cancel) && !html.includes(monitor.export))
      assert.ok(html.includes('dir="ltr">C:\\Owned\\background.txt'))
      const finishing = render(InstallationPage, { page: { busy: true, finishing: true, active, reports: [] }, language, run })
      assert.ok(finishing.includes(monitor.states.Finishing))
      assert.match(finishing, /class="button quiet" disabled=""/)
      const completed = render(InstallationPage, { page: { busy: false, finishing: false, active: { ...active, state: 'Completed' }, reports: [] }, language, run })
      assert.ok(completed.includes(monitor.export) && !completed.includes(monitor.cancel))
    })
    check(language + ': Control Center opens via restored page state and exposes management cards', () => {
      const original = { ...ui.defaultState }
      try {
        Object.assign(ui.defaultState, { language, direction: language === 'ar' ? 'rtl' : 'ltr', page: 'control', activeSidebarItem: 'ControlCenter',
          controlPage: { historyCount: 7, historyIncludesTests: false } })
        const html = render(ui.default, {})
        const esc = (s) => s.replaceAll('&', '&amp;')
        assert.ok(html.includes(lang.controlCenter) && html.includes(esc(lang.control.management)) && html.includes(esc(lang.control.files)))
        assert.match(html, /class="nav-item-root active"[^>]*aria-current="page"/)
      } finally { Object.assign(ui.defaultState, original) }
    })
    const id = 'a'.repeat(32)
    const extension = browser => ({ browser, id, profile: 'Default', name: 'Owned shared fixture', version: '1.0', installationLocation: 'C:/owned-fixture/'+browser, enabledState: 'Installed' })
    const items = [extension('Google Chrome'), extension('Microsoft Edge'), extension('Brave')]
    check(language + ': sidebar opens extensions and the page selects the first detected browser', () => {
      const original = { ...ui.defaultState }
      try {
        Object.assign(ui.defaultState, { language, direction: language === 'ar' ? 'rtl' : 'ltr', page: 'extensions', activeSidebarItem: 'BrowserExtensions', extensionsPage: { scanned: true, browsers: ['Google Chrome','Microsoft Edge','Brave'], items } })
        const html = render(ui.default, {})
        const sidebar = html.slice(0, html.indexOf('<main'))
        assert.doesNotMatch(html, /All Extensions|كافة ملحقات المستعرض/)
        assert.equal((html.match(/class="app-row ext-row"/g) || []).length, 1)
        assert.match(sidebar, /class="nav-group-header active"/)
        assert.match(sidebar, /class="nav-sub-item active"[^>]*aria-current="page"/)
        assert.ok(sidebar.includes('Google Chrome') && sidebar.includes('Microsoft Edge') && sidebar.includes('Brave'))
        assert.match(html, /role="tab" aria-selected="true"[^]*?Google Chrome/)
      } finally { Object.assign(ui.defaultState, original) }
    })
    for (const browser of ['','Google Chrome','Microsoft Edge','Brave','All']) {
      check(language + ': isolated browser tab ' + browser, () => {
        const html = render(ui.ExtensionsPage, { page: { loading: false, scanned: true, items }, lang, run, selectedBrowser: browser, onSelectBrowser: () => {} })
        assert.equal((html.match(/class="app-row ext-row"/g) || []).length, 1)
        assert.equal((html.match(/role="tab"/g) || []).length, 3)
        assert.equal((html.match(/role="tab" aria-selected="true"/g) || []).length, 1)
        assert.match(html, /class="title-count">\(1\)/)
        assert.doesNotMatch(html, /All Extensions|كافة ملحقات المستعرض|Group by browser|تجميع حسب المتصفح/)
        assert.doesNotMatch(html, /إدارة داخل المتصفح|Manage in browser/)
        assert.equal((html.match(/class="browser-icon/g) || []).length >= 3, true)
      })
    }
    check(language + ': all supported browsers have logos and extension selection is available', () => {
      const browsers = ['Google Chrome', 'Microsoft Edge', 'Brave', 'Opera', 'Vivaldi']
      const html = render(ui.ExtensionsPage, {
        page: { loading: false, scanned: true, items: browsers.map(browser => ({ ...extension(browser), managementCapability: 'Browser' })) }, lang, run,
        selectedBrowser: 'Vivaldi', onSelectBrowser: () => {},
      })
      assert.equal((html.match(/<img class="browser-icon"/g) || []).length, browsers.length + 1)
      assert.doesNotMatch(html, /browser-icon-fallback/)
      assert.equal((html.match(/type="checkbox"/g) || []).length, 2)
      assert.doesNotMatch(html, /type="checkbox"[^>]*disabled=""/)
      assert.ok(html.includes(lang.selectAllExtensions))
    })
    check(language + ': managed extensions cannot be selected for browser actions', () => {
      const html = render(ui.ExtensionsPage, { page: { scanned: true, items: [{ ...extension('Microsoft Edge'), managementCapability: 'Browser', isPolicyManaged: true }] }, lang, run, selectedBrowser: 'Microsoft Edge', onSelectBrowser: () => {} })
      assert.equal((html.match(/type="checkbox"[^>]*disabled=""/g) || []).length, 2)
    })
    check(language + ': incomplete inventory retains valid rows and warning', () => {
      const html = render(ui.ExtensionsPage, { page: { scanned: true, incomplete: true, items }, lang, run, selectedBrowser: 'All', onSelectBrowser: () => {} })
      assert.match(html, /class="extension-scan-warning" role="status"/)
      assert.equal((html.match(/class="app-row ext-row"/g) || []).length, 1)
    })
    check(language + ': detected empty browser keeps its tab and an honest empty state', () => {
      const html = render(ui.ExtensionsPage, { page: { scanned: true, browsers: ['Google Chrome'], items: [] }, lang, run, selectedBrowser: '', onSelectBrowser: () => {} })
      assert.equal((html.match(/role="tab"/g) || []).length, 1)
      assert.match(html, /Google Chrome/)
      assert.doesNotMatch(html, /Microsoft Edge|Brave/)
      assert.ok(html.includes(lang.noExtensionsView))
    })
    check(language + ': repeated extension ID in separate profiles stays as two instances', () => {
      const first = extension('Brave')
      const second = { ...first, profile: 'Profile 1', installationLocation: 'C:/owned-fixture/Brave/Profile 1' }
      const html = render(ui.ExtensionsPage, { page: { scanned: true, browsers: ['Brave'], items: [first, second] }, lang, run, selectedBrowser: 'Brave', onSelectBrowser: () => {} })
      assert.equal((html.match(/class="app-row ext-row"/g) || []).length, 2)
      assert.match(html, /Profile 1/)
      assert.match(html, /Default/)
    })
    check(language + ': no detected browsers creates no fake tabs', () => {
      const html = render(ui.ExtensionsPage, { page: { scanned: true, browsers: [], items: [] }, lang, run, selectedBrowser: 'Google Chrome', onSelectBrowser: () => {} })
      assert.doesNotMatch(html, /role="tab"|role="tablist"/)
      assert.ok(html.includes(lang.extensionNoBrowsersFound))
    })
    for (const loading of [false, true]) {
      check(language + ': unscanned browser counts never display zero; loading=' + loading, () => {
        const html = render(ui.ExtensionsPage, { page: { scanned: false, loading, browsers: ['Microsoft Edge'], items: [] }, lang, run, selectedBrowser: '', onSelectBrowser: () => {} })
        assert.doesNotMatch(html, /class="sub-tab-badge">0<|class="title-count">\(0\)/)
        assert.ok(html.includes(loading ? lang.scanning : lang.notScanned))
      })
    }
    check(language + ': empty failed scan shows an error, not a successful empty result', () => {
      const html = render(ui.ExtensionsPage, { page: { scanned: false, error: 'Fixture scan unavailable', items: [] }, lang, run, selectedBrowser: 'All', onSelectBrowser: () => {} })
      assert.match(html, /class="empty-state extension-error"/)
      assert.match(html, /Fixture scan unavailable/)
    })
    check(language + ': mixed queue completes its progress without inventing successful removals', () => {
      const results = ['Succeeded','Failed','Skipped','Skipped'].map((state,index)=>({state,app:{id:'owned-'+index,name:'Owned fixture '+index,icon:null}}))
      const html = render(ui.ProgressDialog, { lang, run, op: { isRunning: false, state: 'PartialFailure', total: 4, processed: 2, successful: 1, failed: 1, skipped: 2, results, queueItems: [], logs: [] } })
      assert.match(html, /data-outcome="(?:CompletedWithSkips|PartialFailure)"/)
      assert.ok(html.includes(language === 'ar' ? 'تمت إزالة 1 من 4' : 'Removed 1 of 4'))
      assert.equal((html.match(/data-state="Cancelled"/g) || []).length, 2)
      assert.ok(html.includes(lang.close))
      assert.ok(!html.includes(lang.stopQueue))
    })
    check(language + ': completed success follows final engine state even if a stop request was recorded', () => {
      const html = render(ui.ProgressDialog, {lang,run,op:{isRunning:false,state:'Succeeded',stopRequested:true,total:1,processed:1,successful:1,failed:0,skipped:0,results:[{app:{id:'owned',name:'Owned fixture'},state:'Succeeded'}]}})
      assert.match(html,/data-outcome="Succeeded"/)
      assert.doesNotMatch(html,/stop-queue|has-failures/)
    })
    check(language + ': results and paused attempts can open a saved AppX log', () => {
      const app = { id: 'owned-appx', name: 'Owned AppX fixture', source: 'MSIX' }
      const item = { app, operationId: 'a1000000000000000000000000000001', state: 'Completed', hasAppxLog: true }
      const state = { isRunning: false, state: 'Succeeded', total: 1, successful: 1, queueItems: [item], results: [] }
      const renderQueue = (op) => render(ui.ProgressDialog, { lang, run, op })
      assert.ok(renderQueue(state).includes(`>${lang.openAppxLog}</button>`))
      const paused = { ...state, needsReview: true, state: 'NeedsUserAttention', successful: 0, app,
        queueItems: [{ ...item, state: 'NeedsUserAttention' }] }
      assert.ok(renderQueue(paused).includes(`>${lang.openAppxLog}</button>`))
      assert.ok(!renderQueue({ ...paused, queueItems: [{ ...item, hasAppxLog: false }] }).includes(lang.openAppxLog))
      const other = { ...item, operationId: 'a1000000000000000000000000000002', app: { id: 'other-appx', name: 'Second owned app' } }
      const multiple = renderQueue({ ...state, total: 2, successful: 2, queueItems: [item, other] })
      assert.ok(multiple.includes(`aria-label="${lang.openAppxLog} · ${app.name}"`))
      assert.ok(multiple.includes(`aria-label="${lang.openAppxLog} · ${other.app.name}"`))
    })
    check(language + ': finished no-removal queue has a visible reason and closes normally', () => {
      const reason = 'Removal was not observed. The program is still registered.'
      const html = render(ui.ProgressDialog, {lang,run,op:{isRunning:false,needsReview:false,state:'PartialFailure',failureCode:'RemovalNotObserved',total:3,processed:1,successful:0,failed:1,skipped:2,results:[{app:{id:'owned',name:'Owned fixture'},state:'Failed',message:reason},{app:{id:'skip1',name:'Skipped one'},state:'Skipped'},{app:{id:'skip2',name:'Skipped two'},state:'Skipped'}]}})
      assert.match(html,/ud-diag/)
      assert.ok(html.includes(language === 'ar' ? 'تمت إزالة 0 من 3' : 'Removed 0 of 3'))
      assert.ok(html.includes(lang.close))
      assert.doesNotMatch(html,/data-testid="queue-review-stop"|data-testid="queue-acknowledge"/)
    })
    check(language + ': Steam waits without claiming success or relaunching the queue', () => {
      const app = {id:'game',name:'Game',registryKey:'HKLM\\Steam App 498240'}
      const op = { isRunning:true, operationState:'Verifying', total:3, app, logs:[], results:[],
        queueItems:[app,{id:'b',name:'B'},{id:'c',name:'C'}].map((item,i)=>({app:item,state:i?'NotStarted':'Verifying'})) }
      const html = render(ui.ProgressDialog,{lang,run,op})
      assert.ok(html.includes(language === 'ar' ? 'سيُعاد التحقق تلقائيًا' : 'Verification will repeat automatically'))
      assert.equal((html.match(/data-state="NotStarted"/g)||[]).length,2)
      assert.doesNotMatch(html,/queue-acknowledge|queue-retry-verification/)
    })
    check(language + ': paused/recovered queue keeps evidence collapsed and consent required', () => {
      const html = render(ui.ProgressDialog, { lang, run, op: { isRunning: false, needsReview: true, total: 4, state: 'NeedsAttention', app: {id:'owned',name:'Owned fixture'}, queueItems: [], results: [], logs: [], status:'Owned review warning', errorDetails:'Owned evidence', exitCode:0, review:{recovered:true,canAcknowledge:true,prepareRemainingLabel:protection.queueReviewPrepareRemaining,items:[]} } })
      assert.match(html, /<details class="ud-diag">/)
      assert.match(html, /<details><summary>/)
      assert.doesNotMatch(html, /<details[^>]*open/)
      assert.match(html, /data-testid="queue-acknowledge" disabled=""/)
      assert.ok(html.includes(protection.queueReviewPrepareRemaining))
      assert.match(html, /data-testid="queue-review-stop"/)
      assert.match(html, /0\/4 · 0%/)
      assert.doesNotMatch(html, /icon-state-badge success/)
    })
    check(language + ': actual app icon is preserved and unavailable app gets a generic fallback', () => {
      const missing = render(ui.AppIcon, {app:{name:'No logo fixture',icon:null},variant:'progress',fallbackLabel:lang.iconUnavailable})
      assert.match(missing, /data-icon-source="unavailable"/)
      assert.ok(missing.includes(lang.iconUnavailable))
      const real = render(ui.AppIcon, {app:{name:'Actual logo fixture',icon:'data:image/png;base64,owned'},variant:'progress',fallbackLabel:lang.iconUnavailable})
      assert.match(real, /data-icon-source="application"/)
      assert.match(real, /loading="eager"/)
      assert.doesNotMatch(real, /app-icon-fallback/)
    })
    check(language + ': exit 1605 diagnostic hides None and retains the actual localized exit field', () => {
      const html = render(ui.ProgressDialog,{lang,run,op:{isRunning:false,needsReview:true,state:'NeedsUserAttention',total:2,processed:2,successful:1,failed:1,skipped:0,results:[],queueItems:[],errorDetails:'Owned diagnostic',failureCode:'None',exitCode:1605}})
      assert.doesNotMatch(html,/>None</)
      assert.match(html,/<bdi dir="ltr">1605<\/bdi>/)
      assert.ok(html.includes(lang.exitCodeLabel))
    })
    check(language + ': absent current registration stays separate from unresolved attempt history', () => {
      const html=render(ui.ProgressDialog,{lang,run,op:{isRunning:true,needsReview:true,state:'NeedsUserAttention',total:2,processed:1,successful:0,failed:1,app:{id:'owned',name:'Owned review fixture'},queueItems:[],results:[],review:{registrationState:'Absent'}}})
      assert.ok(html.includes(lang.registrationAbsent))
      assert.ok(html.includes(lang.queueHistoryHint))
      assert.ok(html.includes(lang.stopAndReview.replaceAll('&', '&amp;')))
      assert.match(html,/0\/2 · 0%/)
      assert.doesNotMatch(html,/icon-state-badge success/)
    })
    check(language + ': prelaunch MSI validation failure shows diagnosis without sentinel exit', () => {
      const html = render(ui.ProgressDialog, {lang,run,op:{isRunning:false,state:'PartialFailure',operationState:'Failed',app:{id:'owned',name:'Owned invalid command'},failureCode:'InvalidMsiCommand',exitCode:null,errorDetails:'The uninstall command has no valid MSI product code.',total:1,processed:1,failed:1,successful:0,skipped:0,queueItems:[{app:{id:'owned',name:'Owned invalid command'},state:'Failed',message:'Invalid MSI product code.\nInvalidMsiCommand\nThe uninstall command has no valid MSI product code.',failureCode:'InvalidMsiCommand',exitCode:null}]}})
      assert.match(html,/ud-diag[^]*?MSI/)
      assert.ok(!html.includes(lang.exitCodeLabel))
      assert.doesNotMatch(html,/>-1</)
    })
    check(language + ': history empty state renders', () => {
      assert.match(render(HistoryPage, { page: { records: [] }, lang, run, onClear: () => {} }), /empty-state/)
    })
    for (const notice of ['Loading history', 'Read failed']) {
      check(language + ': pending or failed history conceals stale data – ' + notice, () => {
        const page = { notice, range: '1–1 / 1', records: [{id: 1, name: 'Stale owner'}] }
        const html = render(HistoryPage, { page, lang, run, onClear: () => {} })
        assert.ok(html.includes('<p role="status">' + notice + '</p>'))
        assert.doesNotMatch(html, /Stale owner|1–1 \/ 1|empty-state|history-pagination-actions/)
      })
    }
    check(language + ': history shows the current range and disables the unavailable direction', () => {
      const page = { records: [{ id: 100, name: 'Owned fixture', date: '2026-01-01 01:02:03' }],
        pageNumber: 1, range: '1–100 / 350', hasOlderPage: true, hasNewerPage: false }
      const html = render(HistoryPage, { page, lang, run, onClear: () => {} })
      assert.ok(html.includes(`aria-label="${lang.historyPagination}"`))
      assert.match(html, /<bdi dir="ltr">1–100 \/ 350<\/bdi>/)
      assert.match(html, new RegExp(`<button[^>]*disabled=""[^>]*>${lang.historyNewerPage}</button>`))
      assert.match(html, new RegExp(`<button class="button quiet">${lang.historyOlderPage}</button>`))
    })
  }
  console.log(`RESULT ${passed} passed / 0 failed (SSR only; no screenshot/native resize claim)`)
} finally { await bundle.close() }
