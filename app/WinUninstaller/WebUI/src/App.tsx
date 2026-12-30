import { lazy, Suspense, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import { flushSync } from 'react-dom'
declare const __APP_VERSION__: string
import {
  AppWindow, ArrowDownAZ, ArrowDownWideNarrow, ArrowUpDown, BadgeCheck,
  ChevronDown, CircleAlert, CircleCheck, Crosshair,
  Clock3, Download, ExternalLink, FileText, FolderOpen, History, Info,
  LayoutGrid, LoaderCircle, Package, Puzzle,
  Power, RefreshCw, RotateCcw, Search, Settings, ShieldCheck, Sliders,
  Trash2, X
} from 'lucide-react'
import './styles.css'
import './theme.css'
import './desktop.css'
import './phase10.css'
import './motion.css'
import './control-center.css'
import './queue-progress.css'
import './uninstall-flow.css'
import './operation-dialog.css'
import './unregistered.css'
import { words } from './ui-strings'
import productIcon from './assets/u77.png'
import { unregisteredErrorText, localizeState, localizeText, queueProgress, inventoryCount, browserGroups, resolveExtensionBrowser, extensionIdentity, extensionPermissionImpact, verifiedQueuePercent, reconcileSearch, queueFailureInfo } from './presentation'
import type { AppItem, ExtensionItem, ResidualItem, State, RequestMessage } from './host-contract'
import type { HostAction, HostOperation } from './host-operations'
import { AppIcon } from './components/AppIcon'
import { BrowserIcon } from './components/BrowserIcon'
import { installationWords } from './installation-strings'
import { VirtualList } from './components/VirtualList'
import { ModalHeader } from './components/ModalHeader'
import { useFocusTrap } from './hooks/use-focus-trap'
import { WorkspaceToolsPanel } from './components/WorkspaceToolsPanel'

type LanguagePack = typeof words.en
type Labels = Record<string, string>
const StartupPage = lazy(() => import('./components/StartupPage').then(module => ({ default: module.StartupPage })))
const InstallationPage = lazy(() => import('./components/InstallationPage').then(module => ({ default: module.InstallationPage })))
const HistoryPage = lazy(() => import('./components/HistoryPage'))
const SettingsDialog = lazy(() => import('./components/SettingsDialog'))
const SoftwareHealthPage = lazy(() => import('./components/SoftwareHealthPage'))

const defaultState: State = {
  language: 'en', direction: 'ltr', reduceMotion: false, settingsOpen: false, notice: '', noticeIsError: false,
  page: 'apps', activeSidebarItem: 'AllApps', navigation: {},
  appsPage: {
    items: [], total: 0, filtered: 0, recent: 0, large: 0, store: 0, bundleware: 0, logged: 0, infrequent: 0,
    windowsApps: 0, thirdPartyApps: 0, selected: 0, category: 'All', sort: 'NameAsc', labels: {},
    operation: { open: false, isRunning: false, isBatch: false, logs: [], results: [] },
    residual: { open: false, items: [], summary: [] }
  },
  historyPage: { records: [], labels: {} },
  extensionsPage: { loading: false, scanned: false, items: [] },
  startupPage: { loading: false, scanned: false, failed: false, failedSources: 0, items: [] },
}

function makeDevPreviewApp(id: string, name: string): AppItem {
  return { id, name, publisher: 'Microsoft Corporation', version: '1.0', size: '24 MB', sizeKb: 24576,
    installDate: '20261106', architecture: '64-bit', installerType: 'EXE', source: 'Fixture', icon: null,
    selected: true, installLocation: '', registryKey: '', uninstallCommand: '', quietUninstallCommand: '' }
}

const devPreviewFirst = makeDevPreviewApp('preview-1', 'Microsoft Visual C++ Runtime')
const devPreviewCurrent = makeDevPreviewApp('preview-2', 'Copilot')

function makeDevPreviewState(): State | null {
  if (!import.meta.env.DEV || typeof window === 'undefined') return null
  const mode = new URLSearchParams(window.location.search).get('preview')
  if (!['confirm', 'running', 'complete', 'residual'].includes(mode || '')) return null
  const complete = mode === 'complete' || mode === 'residual'
  const operation: State['appsPage']['operation'] = {
    open: mode === 'running' || mode === 'complete', preview: true, isRunning: mode === 'running', isBatch: true,
    state: complete ? 'Succeeded' : 'Running', operationState: complete ? 'Completed' : 'Running', total: 2,
    processed: complete ? 2 : 1, successful: complete ? 2 : 1, failed: 0, skipped: 0, remaining: 0,
    elapsed: '00:01:44', status: complete ? 'Both applications were removed successfully.' : 'Waiting for the uninstaller and its workers',
    stage: complete ? 'Verified removal' : 'Waiting for the uninstaller and its workers', app: devPreviewCurrent,
    queueItems: [
      { operationId: 'preview-op-1', app: devPreviewFirst, state: 'Completed' },
      { operationId: 'preview-op-2', app: devPreviewCurrent, state: complete ? 'Completed' : 'Running' },
    ],
    results: complete
      ? [{ app: devPreviewFirst, state: 'Succeeded', message: 'Verified removal' }, { app: devPreviewCurrent, state: 'Succeeded', message: 'Verified removal' }]
      : [{ app: devPreviewFirst, state: 'Succeeded', message: 'Verified removal' }],
    logs: ['Synthetic visual preview. No uninstall engine was started.'],
  }
  return {
    ...defaultState,
    appsPage: {
      ...defaultState.appsPage,
      items: [devPreviewFirst, devPreviewCurrent], total: 2, filtered: 2, selected: 2,
      confirm: mode === 'confirm' ? devPreviewCurrent : null,
      operation,
      residual: mode === 'residual' ? {
        open: true, reviewId: 'preview-residual', selectionVersion: 1, scannedLocations: 6, size: '0 B', foundSelectable: true,
        summary: [], groups: [{ app: devPreviewCurrent, offset: 0, count: 3, status: 'Verified installation leftovers' }],
        items: [
          { index: 0, itemId: 'preview-0', title: 'Application data', path: 'C:\\Users\\Preview\\AppData\\Local\\Copilot', size: '212.4 MB', canClean: true, canSelectInBulk: false, selected: false },
          { index: 1, itemId: 'preview-1', title: 'Cached package data', path: 'C:\\Users\\Preview\\AppData\\Local\\Packages\\Copilot', size: '66.5 MB', canClean: true, canSelectInBulk: false, selected: false },
          { index: 2, title: 'Registry evidence', path: 'HKCU\\Software\\Preview\\Copilot', size: 'Review only', canClean: false, selected: false },
        ],
      } : defaultState.appsPage.residual,
    },
  }
}

const devPreviewState = makeDevPreviewState()

function useHost() {
  const [state, setState] = useState<State>(devPreviewState || defaultState)
  const [hasHostState, setHasHostState] = useState(Boolean(devPreviewState))
  const [toast, setToast] = useState('')
  const [toastIsError, setToastIsError] = useState(false)
  const [sharedDetailsId, setSharedDetailsId] = useState('')
  const sharedDetailsIdRef = useRef('')
  const stateRef = useRef(state)
  const pending = useRef(new Map<string, (message: RequestMessage) => void>())

  const send = useCallback((op: HostOperation, payload: Record<string, unknown> = {}) => new Promise<RequestMessage>((resolve, reject) => {
    if (op === 'openDetails' && typeof payload.appId === 'string') {
      sharedDetailsIdRef.current = payload.appId
      setSharedDetailsId(payload.appId)
    } else if (op === 'closeDetails') {
      sharedDetailsIdRef.current = stateRef.current.appsPage?.details?.id || sharedDetailsIdRef.current
    }
    const id = crypto.randomUUID()
    const timer = window.setTimeout(() => { pending.current.delete(id); reject(new Error('The desktop host did not respond.')) }, 30000)
    pending.current.set(id, message => {
      clearTimeout(timer)
      if (message.type === 'response' && !message.ok) {
        reject(new Error(message.error || 'Request failed'))
      } else {
        resolve(message)
      }
    })
    window.chrome?.webview?.postMessage({ id, op, payload })
    if (!window.chrome?.webview) {
      clearTimeout(timer)
      pending.current.delete(id)
      reject(new Error('This interface must run inside Uninstaller 77.'))
    }
  }), [])

  useEffect(() => {
    const webview = window.chrome?.webview
    if (!webview) return
    const applyState = (next: State) => {
      if ((next.revision ?? 0) < (stateRef.current.revision ?? 0)) return
      const previousHasDetails = Boolean(stateRef.current.appsPage?.details)
      const nextHasDetails = Boolean(next.appsPage?.details)
      const wantsSharedTransition = Boolean(sharedDetailsIdRef.current && nextHasDetails && !previousHasDetails)
      const prefersMotion = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches || next.reduceMotion
      const transitionDocument = document as Document & { startViewTransition?: (callback: () => void) => unknown }
      const commit = () => flushSync(() => {
        if ((next.revision ?? 0) < (stateRef.current.revision ?? 0)) return
        stateRef.current = next
        setState(next)
        setHasHostState(true)
      })
      if (wantsSharedTransition && !prefersMotion && transitionDocument.startViewTransition) {
        try { transitionDocument.startViewTransition(commit) } catch { commit() }
      } else commit()
      if (previousHasDetails && !nextHasDetails) {
        window.setTimeout(() => {
          if (!stateRef.current.appsPage?.details) {
            sharedDetailsIdRef.current = ''
            setSharedDetailsId('')
          }
        }, 280)
      }
    }
    const receive = (event: MessageEvent<RequestMessage>) => {
      const message = event.data
      if (message.type === 'state') { applyState(message.state); return }
      if (message.type === 'error') { setToastIsError(true); setToast(message.error); return }
      const resolve = pending.current.get(message.id)
      if (resolve) {
        pending.current.delete(message.id)
        if (message.state) applyState(message.state)
        resolve(message)
      }
    }
    webview.addEventListener('message', receive)
    void send('getState').catch(error => { setToastIsError(true); setToast(error.message) })
    return () => webview.removeEventListener('message', receive)
  }, [send])

  const act = useCallback(async (op: HostOperation, payload: Record<string, unknown> = {}) => {
    try {
      if (stateRef.current.measurePerformance && (op === 'search' || op === 'sort'))
        void send('performanceMark', { action: op === 'search' ? 'Search' : 'Sort' })
      await send(op, payload)
      return true
    } catch (error) {
      setToastIsError(true)
      setToast(error instanceof Error ? error.message : String(error))
      return false
    }
  }, [send])

  useEffect(() => {
    if (!toast) return
    const timer = window.setTimeout(() => setToast(''), 4600)
    return () => clearTimeout(timer)
  }, [toast])

  return { state, setState, hasHostState, act, toast, setToast, toastIsError, setToastIsError, sharedDetailsId }
}

function App() {
  const host = useHost()
  if (!host.hasHostState && typeof window !== 'undefined' && window.chrome?.webview) {
    return <div className="desktop-startup" aria-busy="true"><img src={productIcon} alt="Uninstaller 77" /></div>
  }
  return <DesktopApp host={host} />
}

function DesktopApp({ host }: { host: ReturnType<typeof useHost> }) {
  const { act, setToast, setToastIsError } = host
  const { sharedDetailsId } = host
  const state = useMemo(() => localizeState(host.state) as State, [host.state])
  const lang = words[state.language] || words.en
  const rtl = state.language === 'ar'
  const p = state.appsPage
  const hp = state.historyPage
  const catalogTitles: Record<string, string> = {
    All: lang.allPrograms, Bundleware: lang.bundleware,
    Recent: lang.recentlyInstalled, Large: lang.largePrograms,
    Infrequent: lang.infrequentlyUsed, Logged: installationWords[state.language].loggedPrograms,
    WindowsApps: lang.builtinWindowsApps, ThirdPartyApps: lang.thirdPartyApps, Store: lang.windowsApps,
  }
  const catalogTitle = catalogTitles[p.category] || p.title || lang.allPrograms
  const labels = p.labels || {}
  const op = p.operation || {}
  const residual = p.residual || {}
  const [search, setSearch] = useState('')
  const pendingSearch = useRef<string | null>(null)
  const [queueReview, setQueueReview] = useState<AppItem[] | null>(null)
  const [programsExpanded, setProgramsExpanded] = useState(true)
  const [extensionsExpanded, setExtensionsExpanded] = useState(true)
  const [extensionBrowser, setExtensionBrowser] = useState('')
  const [windowsAppsExpanded, setWindowsAppsExpanded] = useState(true)
  const lastNotice = useRef('')
  const mainPanelRef = useRef<HTMLElement>(null)

  const selectedItems: AppItem[] = useMemo(() => (p.items || []).filter((item: AppItem) => item.selected && item.canUninstall !== false), [p.items])

  useEffect(() => {
    const panel = mainPanelRef.current
    const systemMotion = window.matchMedia('(prefers-reduced-motion: reduce)')
    if (!panel || state.reduceMotion || systemMotion.matches || typeof panel.animate !== 'function') return
    const entrance = panel.animate([
      { opacity: 0.45, transform: 'translateY(7px)' },
      { opacity: 1, transform: 'translateY(0)' }
    ], { duration: 220, easing: 'cubic-bezier(.2,.8,.2,1)' })
    const stop = () => entrance.cancel()
    systemMotion.addEventListener('change', stop)
    return () => { entrance.cancel(); systemMotion.removeEventListener('change', stop) }
  }, [state.page, p.category, state.reduceMotion])

  useEffect(() => {
    const next = reconcileSearch(search, pendingSearch.current, p.search || '')
    pendingSearch.current = next.pending
    if (next.draft !== search) setSearch(next.draft)
  }, [p.search, search])
  useEffect(() => {
    const timer = window.setTimeout(() => { if (search !== (p.search || '')) void act('search', { value: search }) }, 110)
    return () => clearTimeout(timer)
  }, [search, p.search, act])

  useLayoutEffect(() => {
    document.documentElement.lang = state.language
    document.documentElement.dir = state.language === 'ar' ? 'rtl' : 'ltr'
    document.documentElement.classList.toggle('reduce-motion', state.reduceMotion)
  }, [state.language, state.direction, state.reduceMotion])

  useEffect(() => {
    if (!state.notice || state.notice === lastNotice.current) return
    lastNotice.current = state.notice
    setToastIsError(Boolean(state.noticeIsError))
    setToast(state.notice)
  }, [state.notice, state.noticeIsError, setToast, setToastIsError])

  useEffect(() => {
    if (!state.measurePerformance) return
    let last = 0
    let idleTimer = 0
    const mark = (action: string) => {
      const now = performance.now()
      if (now - last < 600) return
      last = now
      void act('performanceMark', { action })
      clearTimeout(idleTimer)
      idleTimer = window.setTimeout(() => void act('performanceMark', { action: 'Idle' }), 2200)
    }
    const scroll = () => mark('Scroll')
    const hover = (event: Event) => { if ((event.target as HTMLElement).closest('.app-icon')) mark('Hover') }
    document.addEventListener('scroll', scroll, true)
    document.addEventListener('mouseover', hover, true)
    return () => { clearTimeout(idleTimer); document.removeEventListener('scroll', scroll, true); document.removeEventListener('mouseover', hover, true) }
  }, [state.measurePerformance, act])

  const renderedRevision = useRef(0)
  useEffect(() => {
    if (!p.hasConfirmedInventory || !p.inventoryRevision || renderedRevision.current === p.inventoryRevision) return
    renderedRevision.current = p.inventoryRevision
    const started = performance.now()
    requestAnimationFrame(() => requestAnimationFrame(() => {
      void act('inventoryRendered', { revision: p.inventoryRevision, durationMs: Math.round(performance.now() - started) })
    }))
  }, [p.hasConfirmedInventory, p.inventoryRevision, act])

  const run = (opName: HostOperation, payload: Record<string, unknown> = {}) => act(opName, payload)
  const navigate = (target: string) => { setQueueReview(null); void run('navigate', { target }) }
  const openExtensions = (browser?: string) => {
    setExtensionBrowser(browser ?? '')
    setExtensionsExpanded(true)
    if (state.page !== 'extensions') navigate('BrowserExtensions')
  }
  const extensionGroups = browserGroups((state.extensionsPage?.items || []) as ExtensionItem[], state.extensionsPage?.browsers || [])
  const activeExtensionBrowser = resolveExtensionBrowser(extensionGroups, extensionBrowser)
  const sidebarNav = useRef<HTMLElement>(null)
  useLayoutEffect(() => {
    const current = sidebarNav.current?.querySelector('[aria-current="page"]')
    current?.scrollIntoView({ block: 'nearest', inline: 'nearest' })
  }, [state.page, state.activeSidebarItem, activeExtensionBrowser, extensionGroups.length, state.language])

  const selectableProgramCount = (p.items || []).filter(app => app.canUninstall !== false).length
  const selectVisible = selectableProgramCount > 0 && p.selected === selectableProgramCount
  const isWindowsCatalog = ['Store', 'WindowsApps', 'ThirdPartyApps'].includes(p.category)
  const activeInventoryState = (isWindowsCatalog ? p.windowsInventoryState : undefined) ?? p.inventoryState
  const activeInventoryError = (isWindowsCatalog ? p.windowsInventoryError : undefined) ?? p.inventoryError

  return (
    <div className={`app-shell ${rtl ? 'rtl' : ''}`} dir={rtl ? 'rtl' : 'ltr'} data-page={state.page}>
      {/* SIDEBAR NAVIGATION */}
      <aside className="sidebar">
        <div className="brand">
          <div className="brand-mark"><img src={productIcon} alt="" /></div>
          <div>
            <strong>{lang.brand}</strong>
            <span className="brand-edition">{lang.edition}</span>
          </div>
        </div>

        <nav ref={sidebarNav} className="sidebar-scroll" aria-label={rtl ? 'التنقل الرئيسي' : 'Main navigation'}>
          {/* Section 1: Programs */}
          <div className="nav-group">
            <button className={`nav-group-header ${state.page === 'apps' && ['AllApps', 'Bundleware', 'RecentApps', 'LargeApps', 'InfrequentApps'].includes(state.activeSidebarItem) ? 'active' : ''}`} aria-expanded={programsExpanded} aria-controls="programs-navigation" onClick={() => setProgramsExpanded(v => !v)}>
              <span className="nav-header-title"><Package size={16} className="nav-icon nav-icon-programs" />{lang.programs}</span>
              <ChevronDown size={14} className={`nav-chevron ${programsExpanded ? '' : 'collapsed'}`} />
            </button>
            <NavDisclosure id="programs-navigation" open={programsExpanded}>
              <button className={`nav-sub-item ${state.activeSidebarItem === 'AllApps' ? 'active' : ''}`} aria-current={state.activeSidebarItem === 'AllApps' && state.page === 'apps' ? 'page' : undefined} onClick={() => navigate('AllApps')}>
                <span>{lang.allPrograms}</span>
                <span className="nav-count">{p.hasConfirmedInventory ? p.total : '—'}</span>
              </button>
              <button className={`nav-sub-item ${state.activeSidebarItem === 'RecentApps' || state.activeSidebarItem === 'Recent' ? 'active' : ''}`} aria-current={(state.activeSidebarItem === 'RecentApps' || state.activeSidebarItem === 'Recent') && state.page === 'apps' ? 'page' : undefined} onClick={() => navigate('RecentApps')}>
                <span>{lang.recentlyInstalled}</span>
                <span className="nav-count">{p.hasConfirmedInventory ? p.recent : '—'}</span>
              </button>
              <button className={`nav-sub-item ${state.activeSidebarItem === 'LargeApps' || state.activeSidebarItem === 'Large' ? 'active' : ''}`} aria-current={(state.activeSidebarItem === 'LargeApps' || state.activeSidebarItem === 'Large') && state.page === 'apps' ? 'page' : undefined} onClick={() => navigate('LargeApps')}>
                <span>{lang.largePrograms}</span>
                <span className="nav-count">{p.hasConfirmedInventory ? p.large : '—'}</span>
              </button>
              <button className={`nav-sub-item ${state.activeSidebarItem === 'Bundleware' ? 'active' : ''}`} onClick={() => navigate('Bundleware')}>
                <span>{lang.bundleware}</span><span className="nav-count">{p.hasConfirmedInventory ? p.bundleware : '—'}</span>
              </button>
              <button className={`nav-sub-item ${state.activeSidebarItem === 'InfrequentApps' ? 'active' : ''}`} onClick={() => navigate('InfrequentApps')}>
                <span>{lang.infrequentlyUsed}</span><span className="nav-count">{p.hasConfirmedInventory ? p.infrequent : '—'}</span>
              </button>
            </NavDisclosure>
          </div>

          <div className="nav-group">
            <button className={`nav-item-root ${state.page === 'startup' || state.activeSidebarItem === 'StartupApps' ? 'active' : ''}`} aria-current={state.page === 'startup' ? 'page' : undefined} onClick={() => navigate('StartupApps')}>
              <span className="nav-root-content"><Power size={16} className="nav-icon" />{lang.startup.title}</span>
            </button>
          </div>

          {/* Section 2: Install Monitor (ETW) */}
          <div className="nav-group">
            <button className={`nav-item-root ${state.page === 'install-monitor' || state.activeSidebarItem === 'InstallMonitor' ? 'active' : ''}`} aria-current={state.page === 'install-monitor' ? 'page' : undefined} onClick={() => navigate('InstallMonitor')}>
              <span className="nav-root-content"><Clock3 size={16} className="nav-icon" />{installationWords[state.language].title}</span>
            </button>
          </div>

          {/* Section 3: Browser Extensions */}
          <div className="nav-group">
            <button className={`nav-group-header ${state.page === 'extensions' || state.activeSidebarItem === 'BrowserExtensions' ? 'active' : ''}`} aria-expanded={extensionsExpanded} aria-controls="extensions-navigation" onClick={() => { if (state.page !== 'extensions') openExtensions(); else setExtensionsExpanded(v => !v) }}>
              <span className="nav-header-title"><Puzzle size={16} className="nav-icon nav-icon-extensions" />{lang.browserExtensions}</span>
              <ChevronDown size={14} className={`nav-chevron ${extensionsExpanded ? '' : 'collapsed'}`} />
            </button>
            <NavDisclosure id="extensions-navigation" open={extensionsExpanded}>
              {extensionGroups.length === 0 && <span className="extension-nav-status" role="status">{state.extensionsPage?.loading ? lang.scanning : state.extensionsPage?.error ? lang.scanError : state.extensionsPage?.scanned ? lang.extensionNoBrowsersFound : lang.notScanned}</span>}
              {extensionGroups.map(group => (
                <button key={group.browser} className={`nav-sub-item ${state.page === 'extensions' && activeExtensionBrowser === group.browser ? 'active' : ''}`} aria-current={state.page === 'extensions' && activeExtensionBrowser === group.browser ? 'page' : undefined} onClick={() => openExtensions(group.browser)}>
                  <span className="extension-nav-label"><BrowserIcon browser={group.browser} />{group.browser}</span>
                  <span className="nav-count">{state.extensionsPage?.loading ? '…' : state.extensionsPage?.scanned ? group.items.length : '—'}</span>
                </button>
              ))}
            </NavDisclosure>
          </div>

          {/* Section 4: Windows Apps */}
          <div className="nav-group">
            <button className={`nav-group-header ${['WindowsApps', 'ThirdPartyApps'].includes(state.activeSidebarItem) || isWindowsCatalog ? 'active' : ''}`} aria-expanded={windowsAppsExpanded} aria-controls="windows-navigation" onClick={() => setWindowsAppsExpanded(v => !v)}>
              <span className="nav-header-title"><WindowsStoreIcon />{lang.windowsApps}</span>
              <ChevronDown size={14} className={`nav-chevron ${windowsAppsExpanded ? '' : 'collapsed'}`} />
            </button>
            <NavDisclosure id="windows-navigation" open={windowsAppsExpanded}>
              <button className={`nav-sub-item ${state.activeSidebarItem === 'WindowsApps' ? 'active' : ''}`} aria-current={state.activeSidebarItem === 'WindowsApps' && state.page === 'apps' ? 'page' : undefined} onClick={() => navigate('WindowsApps')}>
                <span>{lang.builtinWindowsApps}</span>
                <span className="nav-count">{p.hasConfirmedInventory ? p.windowsApps : '—'}</span>
              </button>
              <button className={`nav-sub-item ${state.activeSidebarItem === 'ThirdPartyApps' ? 'active' : ''}`} aria-current={state.activeSidebarItem === 'ThirdPartyApps' && state.page === 'apps' ? 'page' : undefined} onClick={() => navigate('ThirdPartyApps')}>
                <span>{lang.thirdPartyApps}</span>
                <span className="nav-count">{p.hasConfirmedInventory ? p.thirdPartyApps : '—'}</span>
              </button>
            </NavDisclosure>
          </div>

          <div className="nav-group">
            <button className={`nav-item-root ${state.page === 'software-health' || state.activeSidebarItem === 'SoftwareHealth' ? 'active' : ''}`} aria-current={state.page === 'software-health' ? 'page' : undefined} onClick={() => navigate('SoftwareHealth')}>
              <span className="nav-root-content"><ShieldCheck size={16} className="nav-icon" />{lang.softwareHealth}</span>
            </button>
          </div>

          {/* Section 5: Control Center */}
          <div className="nav-group">
            <button className={`nav-item-root ${state.page === 'control' || state.activeSidebarItem === 'ControlCenter' ? 'active' : ''}`} aria-current={state.page === 'control' ? 'page' : undefined} onClick={() => navigate('ControlCenter')}>
              <span className="nav-root-content"><Sliders size={16} className="nav-icon nav-icon-control" />{lang.controlCenter}</span>
            </button>
          </div>
        </nav>

        {/* Bottom Sidebar: History & Settings */}
        <div className="sidebar-bottom">
          <button className={`nav-sub-item ${state.page === 'history' || state.activeSidebarItem === 'History' ? 'active' : ''}`} aria-current={state.page === 'history' ? 'page' : undefined} onClick={() => navigate('History')}>
            <span className="nav-bottom-item"><History size={15} className="nav-icon nav-icon-history" />{lang.uninstallHistory}</span>
          </button>
          <button className="nav-sub-item" onClick={() => void run('openSettings')}>
            <span className="nav-bottom-item"><Settings size={15} className="nav-icon nav-icon-settings" />{lang.settings}</span>
          </button>
        </div>
      </aside>

      {/* MAIN VIEWPORT */}
      <main className="main-panel" ref={mainPanelRef}>
        {state.page === 'apps' && (
          <>
            <header className="page-header">
              <div className="program-title-block">
                <h1>
                  {catalogTitle}
                  <span className="title-count">({p.hasConfirmedInventory ? p.filtered : '—'})</span>
                </h1>
                <p className="subtitle">{isWindowsCatalog ? lang.windowsAppsIntro : lang.appsIntro}</p>
              </div>
              <div className="header-actions program-header-actions">
                <div className={`program-selection-actions ${p.selected > 0 ? 'is-active' : ''}`}
                  aria-hidden={p.selected === 0 || undefined} inert={p.selected === 0 || undefined}>
                  <span className="bulk-bar-count program-selection-count" role="status" aria-live="polite"><bdi dir="ltr"><b>{p.selected}</b></bdi> {lang.selectedCount}</span>
                  <button className="button primary bulk-remove-button" aria-label={`${lang.uninstall} (${selectedItems.length})`} disabled={!selectedItems.length}
                    onClick={() => setQueueReview(selectedItems.map(item => ({ ...item })))}>
                    <Trash2 size={15} />
                    {lang.uninstall} ({selectedItems.length})
                  </button>
                </div>
                <button className="button quiet" disabled={p.isLoading || !p.hasConfirmedInventory} onClick={() => void run('pickWindowTarget')}><Crosshair size={15} />{rtl ? 'تحديد نافذة' : 'Pick window'}</button>
                {p.hasPendingQueueReview && <button className="button quiet" data-testid="open-queue-review" onClick={() => void run('openQueueReview')}><CircleAlert size={15} />{lang.pendingReview}</button>}
                {isWindowsCatalog && <button className="button quiet" onClick={() => void run('openWindowsAppsSettings')}><ExternalLink size={15} />{lang.windowsAppsSettings}</button>}
                <button className="button quiet refresh-button" aria-label={lang.refresh} disabled={p.isLoading} onClick={() => void run('refresh')} title={lang.refresh}>
                  <RotateCcw size={15} className={p.isLoading ? 'spin' : ''} /><span className="refresh-label">{lang.refresh}</span>
                </button>
              </div>
            </header>

            <section className="apps-surface">
              {p.category === 'Infrequent' && <p role="note">{rtl ? 'يعتمد التصنيف على وقت تركيز قديم رصده مستكشف ويندوز للملف المطابق للأيقونة. قد تكون سجلات الاستخدام ناقصة.' : 'Based on older Explorer focus evidence for the matching icon executable. Usage records may be incomplete.'}</p>}
              {p.category === 'Bundleware' && <p role="note">{rtl ? 'مكونات مرتبطة بتسجيل برنامج أصل. قد تكون ضرورية له.' : 'Components linked to a parent registration. They may be required by it.'}</p>}
              <div className="toolbar">
                <label className="searchbox">
                  <Search size={16} />
                  <input type="search" maxLength={256} aria-label={lang.search} value={search} onChange={e => { pendingSearch.current = e.target.value; setSearch(e.target.value) }} placeholder={lang.search} />
                </label>
                <div className="toolbar-controls">
                  <SortButton mode="NameAsc" current={p.sort} label={labels.sortNameLabel || (rtl ? 'الاسم' : 'Name')} icon={<ArrowDownAZ size={14} />} act={act} />
                  <SortButton mode="SizeDesc" current={p.sort} label={labels.sortSizeLabel || lang.size} icon={<ArrowDownWideNarrow size={14} />} act={act} />
                  <SortButton mode="DateDesc" current={p.sort} label={labels.sortDateLabel || lang.installDate} icon={<ArrowUpDown size={14} />} act={act} />
                </div>
              </div>

              <div className="table-head">
                <input type="checkbox" aria-label={lang.selectVisible} title={lang.selectVisible}
                  checked={selectVisible} disabled={!selectableProgramCount}
                  ref={input => { if (input) input.indeterminate = p.selected > 0 && !selectVisible }}
                  onChange={e => void run('selectAll', { selected: e.target.checked, scopeVersion: p.selectionScopeVersion ?? 0 })} />
                <div className="head-app-name">{labels.applicationColumnLabel || lang.application} ({p.hasConfirmedInventory ? p.filtered : '—'})</div>
                <div>{labels.sizeColumnLabel || lang.size}</div>
                <div>{labels.installedColumnLabel || lang.installDate}</div>
                <div>{labels.versionColumnLabel || lang.version}</div>
                <div className="align-center">{lang.actions}</div>
              </div>

              {p.isLoading && p.hasConfirmedInventory && (
                <div className="inventory-refresh" role="status"><LoaderCircle size={16} className="spin" />{lang.refreshing}<span>{lang.stages[p.inventoryStage as keyof typeof lang.stages] || p.inventoryStage}</span></div>
              )}
              {['Failed', 'Partial'].includes(activeInventoryState || '') && (
                <div className="inventory-error" role="alert"><CircleAlert size={18} /><div><strong>{activeInventoryState === 'Partial' ? lang.inventoryPartial : lang.inventoryFailed}</strong><p>{activeInventoryError}</p>{p.inventoryExportNotice && <p>{p.inventoryExportNotice}</p>}</div><button className="button quiet" onClick={() => void run('refresh')}>{lang.retry}</button></div>
              )}
              {activeInventoryState === 'Failed' && !p.hasConfirmedInventory ? null : !p.hasConfirmedInventory ? (
                <InventoryLoading stage={p.inventoryStage || 'Loading'} lang={lang} />
              ) : (p.items || []).length === 0 ? (
                activeInventoryState === 'Failed' || activeInventoryState === 'Partial' ? null : <div className="empty-state">
                  <div className="empty-icon"><Search /></div>
                  <strong>{lang.emptyApps}</strong>
                </div>
              ) : (
                <VirtualList items={p.items as AppItem[]} rowHeight={54} render={(app: AppItem) => (
                  <AppRow app={app} lang={lang} run={run} sharedDetailsId={sharedDetailsId} scopeVersion={p.selectionScopeVersion ?? 0} />
                )} />
              )}

            </section>
          </>
        )}

        {state.page === 'extensions' && (
          <ExtensionsPage page={state.extensionsPage} lang={lang} run={run} selectedBrowser={activeExtensionBrowser} onSelectBrowser={setExtensionBrowser} />
        )}

        {state.page === 'startup' && (
          <Suspense fallback={<div role="status">{lang.startup.title}</div>}>
            <StartupPage page={state.startupPage} lang={lang} run={run} />
          </Suspense>
        )}

        {state.page === 'software-health' && (
          <Suspense fallback={<div role="status">{lang.softwareHealth}</div>}>
            <SoftwareHealthPage page={state.healthPage} language={state.language} run={run} />
          </Suspense>
        )}

        {state.page === 'control' && (
          <ControlPage lang={lang} run={run} page={state.controlPage || {}} inventory={p} scope={{ title: catalogTitle, search: p.search || '', count: p.filtered, ready: Boolean(p.hasConfirmedInventory) }} />
        )}

        {state.page === 'install-monitor' && (
          <Suspense fallback={<div role="status">{installationWords[state.language].title}</div>}>
            <InstallationPage page={state.installationPage} language={state.language} run={run} />
          </Suspense>
        )}

        {state.page === 'history' && (
          <Suspense fallback={<div role="status">{lang.uninstallHistory}</div>}><HistoryPage page={hp} lang={lang} run={run} onClear={() => void run('clearHistory')} /></Suspense>
        )}
      </main>

      {/* MODALS */}
      {p.unregistered?.open && <UnregisteredDialog review={p.unregistered} lang={lang} run={run} />}
      {p.details && <DetailsDialog app={p.details} labels={labels} lang={lang} run={run} close={() => void run('closeDetails')} sharedDetailsId={sharedDetailsId} />}

      {p.confirm && (
        <UninstallConfirmation key={p.confirm.id} items={[p.confirm]} lang={lang} protectDefault={state.queueProtectionSettings?.enabled} close={() => void run('cancelConfirm')}
          execute={options => run('confirmUninstall', { appId: p.confirm?.id, ...options })} />
      )}

      {queueReview && (
        <UninstallConfirmation items={queueReview} lang={lang} protectDefault={state.queueProtectionSettings?.enabled} close={() => setQueueReview(null)}
          execute={async options => {
            const accepted = await run('runBatch', { appIds: queueReview.map(item => item.id), ...options })
            if (accepted) setQueueReview(null)
            return accepted
          }} />
      )}

      {op.open && !residual.open && <ProgressDialog op={{ ...op, residual }} lang={lang} run={run} />}

      {residual.historyScanId && <HistoryScanDialog residual={residual} lang={lang} run={run} />}
      {residual.open && <ResidualDialog key={residual.reviewId} residual={residual} lang={lang} run={run} />}

      {state.settingsOpen && <Suspense fallback={null}><SettingsDialog state={state} lang={lang} run={run} /></Suspense>}

      {host.toast && (
        <div role="status" className={`toast ${host.toastIsError ? 'error' : 'success'}`}>
          <span>{host.toastIsError ? <CircleAlert size={17} /> : <BadgeCheck size={17} />}</span>
          <p>{localizeText(host.toast, state.language)}</p>
          <button onClick={() => { setToast('') }} aria-label={lang.close}><X size={16} /></button>
        </div>
      )}
    </div>
  )
}

function WindowsStoreIcon() {
  return <svg className="nav-icon nav-icon-windows" width="18" height="18" viewBox="0 0 24 24" aria-hidden="true" focusable="false">
    <path d="M8 7V5a4 4 0 0 1 8 0v2" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" />
    <path d="M4 6.5h16l1 13.2a2 2 0 0 1-2 2.3H5a2 2 0 0 1-2-2.3L4 6.5Z" fill="#edf3f8" stroke="#c2d1df" strokeWidth=".7" strokeLinejoin="round" />
    <path d="M7.5 10.5h4v4h-4Z" fill="#f25022" />
    <path d="M12.5 10.5h4v4h-4Z" fill="#7fba00" />
    <path d="M7.5 15.5h4v4h-4Z" fill="#00a4ef" />
    <path d="M12.5 15.5h4v4h-4Z" fill="#ffb900" />
  </svg>
}

function NavDisclosure({ id, open, children }: { id: string; open: boolean; children: ReactNode }) {
  return <div id={id} className="nav-disclosure" data-open={open} aria-hidden={!open} inert={!open}>
    <div className="nav-disclosure-content"><div className="nav-sub-list">{children}</div></div>
  </div>
}

function SortButton({ mode, current, label, icon, act }: { mode: string; current: string; label: string; icon: ReactNode; act: HostAction }) {
  const selected = String(current || '')
  const reverse: Record<string, string> = { NameAsc: 'NameDesc', SizeDesc: 'SizeAsc', DateDesc: 'DateAsc' }
  const active = selected === mode || selected === reverse[mode]
  const next = selected === mode ? reverse[mode] || mode : mode
  return (
    <button aria-pressed={active} className={`sort-button ${active ? 'active' : ''}`} onClick={() => void act('sort', { value: next })}>
      {icon}<span>{label}</span>
    </button>
  )
}

function AppRow({ app, lang, run, sharedDetailsId = '', scopeVersion = 0 }: { app: AppItem; lang: LanguagePack; run: HostAction; sharedDetailsId?: string; scopeVersion?: number }) {
  const blocked = app.canUninstall === false
  return (
    <div className={`app-row ${app.selected ? 'is-selected' : ''}`}>
      <input type="checkbox" aria-label={`${lang.selectApplication}: ${app.name}`} checked={app.selected} disabled={blocked} onChange={e => void run('selectApp', { appId: app.id, selected: e.target.checked, scopeVersion })} />
      <div className="app-name-cell">
        <AppIcon app={app} selected={app.selected} variant="list" sharedTransition={sharedDetailsId === app.id} />
        <div className="app-name-meta">
          <strong title={app.name}><bdi dir="auto">{app.name}</bdi></strong>
          <span className="publisher-chip" title={blocked ? lang.removalBlockedReason : undefined}><bdi dir="auto">{app.publisher || localizeText('Unknown', lang === words.ar ? 'ar' : 'en')}</bdi>{blocked && <> · {lang.removalBlocked}</>}</span>
        </div>
      </div>
      <div className="cell-dim"><bdi dir="auto">{app.size}</bdi></div>
      <div className="cell-dim"><bdi dir="auto">{app.installDate}</bdi></div>
      <div className="cell-dim" title={app.version || ''}><bdi dir="ltr">{app.version || '—'}</bdi></div>
      <div className="row-actions align-center">
        {blocked ? <button className="icon-action-button" title={lang.windowsAppsSettings} aria-label={`${lang.windowsAppsSettings}: ${app.name}`} onClick={() => void run('openWindowsAppsSettings')}>
          <ExternalLink size={16} />
        </button> : <button className="icon-action-button trash" title={lang.uninstall} aria-label={`${lang.uninstall}: ${app.name}`} onClick={() => void run('promptUninstall', { appId: app.id })}>
          <Trash2 size={16} />
        </button>}
        <button className="icon-action-button" title={lang.details} aria-label={`${lang.details}: ${app.name}`} onClick={() => void run('openDetails', { appId: app.id })}>
          <Info size={16} />
        </button>
      </div>
    </div>
  )
}

function SkeletonRows() {
  return (
    <div className="skeleton-list">
      {Array.from({ length: 8 }, (_, i) => (
        <div className="skeleton-row" key={i}><i /><span /><span /><span /></div>
      ))}
    </div>
  )
}

// ---------------- BROWSER EXTENSIONS VIEW ----------------
function SelectionBar({ count, lang, label = lang.selectedCount, clear, review, action }: {
  count: number; lang: LanguagePack; label?: string; clear: () => void; review?: () => void; action?: ReactNode
}) {
  return <footer className="workspace-selection">
    <span role="status">{label} <bdi dir="ltr">{count}</bdi></span>
    <button className="button quiet" onClick={clear}>{lang.residualDeselectAll}</button>
    {review && <button className="button primary" onClick={review}><Trash2 size={15} />{lang.uninstall} <bdi dir="ltr">({count})</bdi></button>}
    {action}
  </footer>
}

function ControlPage({ lang, run, page, inventory, scope }: {
  lang: LanguagePack; run: HostAction; page: NonNullable<State['controlPage']>; inventory: State['appsPage']
  scope: { title: string; search: string; count: number; ready: boolean }
}) {
  const text = lang.control
  const [busyAction, setBusyAction] = useState<string | null>(null)
  const busyRef = useRef(false)
  const invoke = async (id: string, action: () => Promise<boolean>) => {
    if (busyRef.current) return
    busyRef.current = true; setBusyAction(id)
    try { await action() } finally { busyRef.current = false; setBusyAction(null) }
  }
  const [packageId, setPackageId] = useState('')
  const queueRunning = Boolean(inventory.operation?.isRunning)
  const pendingReview = Boolean(inventory.hasPendingQueueReview)
  const tools = [
    { id: 'restore', icon: <RotateCcw />, title: lang.quarantineRestore, desc: lang.quarantineRestoreDesc, cta: text.restore, action: () => run('restoreQuarantine') },
    { id: 'pendingDeletion', icon: <FolderOpen />, title: lang.pendingDeletionTitle, desc: lang.pendingDeletionDescription,
      cta: text.review, disabled: queueRunning || pendingReview, action: () => run('reviewPendingDeletion') },
    { id: 'history', icon: <History />, title: lang.uninstallHistory, desc: lang.historyCardDesc, cta: text.open, action: () => run('navigate', { target: 'History' }) },
    { id: 'export', icon: <Download />, title: lang.exportApps, desc: lang.exportAppsDesc, cta: text.export, disabled: !scope.ready || !inventory.canExportInventory || inventory.isLoading, action: () => run('exportApps') },
    { id: 'windows', icon: <WindowsStoreIcon />, title: text.windowsSettings, desc: text.windowsSettingsDescription, cta: text.open, action: () => run('openWindowsAppsSettings') },
    { id: 'report', icon: <FileText />, title: text.supportReport, desc: text.supportDescription, cta: text.save, action: () => run('exportSupportReport') },
    { id: 'settings', icon: <Settings />, title: text.settings, desc: text.settingsDescription, cta: text.open, action: () => run('openSettings') }
  ]
  const folders = [
    { id: 'Logs', title: text.logs, desc: text.logsDescription, icon: <FileText size={19} /> },
    { id: 'Quarantine', title: text.quarantine, desc: text.quarantineDescription, icon: <RotateCcw size={19} /> },
    { id: 'Application', title: text.application, desc: text.applicationDescription, icon: <FolderOpen size={19} /> }
  ]
  return <div className="control-page control-workspace">
    <header className="page-header"><div><h1>{lang.controlCenter}</h1><p className="subtitle">{lang.controlCenterDesc}</p></div>
      <button className="button quiet" disabled={busyAction !== null || inventory.isLoading || queueRunning} onClick={() => void invoke('refresh', () => run('refreshControlCenter'))}>
        <RefreshCw size={15} className={inventory.isLoading || busyAction === 'refresh' ? 'spin' : ''} />{text.refresh}
      </button>
    </header>
    <section className="control-summary" aria-label={lang.controlCenter}>
      <div><span>{text.installed}</span><strong><bdi dir="ltr">{inventory.hasConfirmedInventory ? inventory.total : '—'}</bdi></strong></div>
      <div><span>{text.history}</span><strong><bdi dir="ltr">{page.historyCount ?? '—'}</bdi></strong>{page.historyIncludesTests && <small>{text.testHistory}</small>}</div>
      <div className={pendingReview ? 'needs-review' : ''}><span>{text.queue}</span><strong className="control-queue-state">{queueRunning ? text.running : pendingReview ? text.pending : text.idle}</strong></div>
    </section>
    <section className="control-section" aria-label={lang === words.ar ? 'تحديثات البرامج' : 'Software updates'}>
      <h2>{lang === words.ar ? 'تحديثات البرامج' : 'Software updates'}</h2>
      <p>{lang === words.ar ? 'يفحص WinGet مصادره المهيأة ويعرض التحديثات المتاحة دون تثبيتها.' : 'WinGet checks its configured sources for available updates without installing them.'}</p>
      {page.packageCheck?.state === 'Running'
        ? <button className="button quiet" onClick={() => void run('cancelPackageUpdates')}>{lang === words.ar ? 'إلغاء الفحص' : 'Cancel check'}</button>
        : <button className="button quiet" disabled={page.packageCheck?.upgradeRunning} onClick={() => void run('checkPackageUpdates')}><RefreshCw size={15} />{lang === words.ar ? 'فحص التحديثات' : 'Check for updates'}</button>}
      {page.packageCheck && !['Idle', 'Running'].includes(page.packageCheck.state) && <div role="status">
        <p>{page.packageCheck.state === 'Completed' ? (lang === words.ar ? 'اكتمل فحص WinGet' : 'WinGet check completed')
          : page.packageCheck.state === 'TimedOut' ? (lang === words.ar ? 'انتهت مهلة الفحص' : 'Check timed out')
          : page.packageCheck.state === 'Cancelled' ? (lang === words.ar ? 'أُلغي الفحص' : 'Check cancelled')
          : (lang === words.ar ? 'تعذر الفحص. تحقق من تثبيت WinGet وإعداد مصادره.' : 'Check failed. Verify WinGet and its source configuration.')}</p>
        {page.packageCheck.state === 'Completed' && <div className="toolbar">
          <select aria-label={lang === words.ar ? 'اختر حزمة للتحديث' : 'Select a package to upgrade'}
            value={page.packageCheck.packages?.some(item => item.id === packageId) ? packageId : ''} onChange={e => setPackageId(e.target.value)}>
            <option value="">{lang === words.ar ? 'اختر حزمة' : 'Select a package'}</option>
            {page.packageCheck.packages?.map(item => <option key={item.id} value={item.id}>{item.name} · {item.installed} → {item.available}</option>)}
          </select>
          <button className="button quiet" disabled={!page.packageCheck.packages?.some(item => item.id === packageId) || page.packageCheck.upgradeRunning} onClick={() => void run('upgradePackage', { id: packageId })}>{lang === words.ar ? 'تحديث الحزمة' : 'Upgrade package'}</button>
        </div>}
        {page.packageCheck.state === 'Completed' && !page.packageCheck.packages?.length && <p>{lang === words.ar ? 'لا توجد صفوف قابلة للاختيار في التقرير. راجع مخرجات WinGet.' : 'No selectable rows were recognized. Review the WinGet output.'}</p>}
        {page.packageCheck.upgradeRunning && <p>{lang === words.ar ? 'التحديث قيد التشغيل' : 'Upgrade running'}</p>}
        {page.packageCheck.upgradeResult && <p>{page.packageCheck.upgradeResult} · {lang === words.ar ? 'أعد الفحص للتحقق' : 'Check again to verify'}</p>}
        {page.packageCheck.report && <pre dir="ltr" style={{ maxHeight: 320, overflow: 'auto', whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{page.packageCheck.report}</pre>}
      </div>}
    </section>
    {page.workspace && <WorkspaceToolsPanel data={page.workspace} run={run} ar={lang === words.ar}
      ready={Boolean(inventory.canExportInventory && !inventory.isLoading && !queueRunning && !pendingReview)} />}
    {pendingReview && <div className="control-review-banner" role="status"><CircleAlert size={21} /><div><strong>{text.pendingTitle}</strong><p>{text.pendingDescription}</p></div><button className="button quiet" disabled={busyAction !== null} onClick={() => void invoke('review', () => run('openQueueReview'))}>{text.review}</button></div>}
    <section className="control-section"><h2>{text.management}</h2><div className="control-tools-grid">
      {tools.map(tool => <article className="control-tool" key={tool.id} data-busy={busyAction === tool.id} aria-busy={busyAction === tool.id}>
        <div className="control-tool-heading"><span className="control-tool-icon">{tool.icon}</span><h3>{tool.title}</h3></div>
        <p>{tool.desc}</p>
        {tool.id === 'export' && <small className="control-export-scope"><bdi dir="auto">{scope.title}</bdi> · <bdi dir="ltr">{scope.ready ? scope.count : '—'}</bdi> {lang.totalShown}{scope.search && <> · <bdi dir="auto">{scope.search}</bdi></>}</small>}
        <button className="button quiet" disabled={busyAction !== null || tool.disabled} onClick={() => void invoke(tool.id, tool.action)}>
          {busyAction === tool.id ? <LoaderCircle size={14} className="spin" /> : tool.id === 'windows' ? <ExternalLink size={14} /> : null}{tool.cta}
        </button>
      </article>)}
    </div></section>
    <section className="control-section"><h2>{text.files}</h2><div className="control-folder-grid">
      {folders.map(folder => <button className="control-folder" disabled={busyAction !== null} key={folder.id} onClick={() => void invoke(folder.id, () => run('openControlFolder', { folder: folder.id }))}>
        <span className="control-folder-icon">{busyAction === folder.id ? <LoaderCircle size={19} className="spin" /> : folder.icon}</span><span><strong>{folder.title}</strong><small>{folder.desc}</small></span><ExternalLink size={14} />
      </button>)}
    </div></section>
  </div>
}

function ExtensionsPage({ page, lang, run, selectedBrowser, onSelectBrowser }: {
  page: State['extensionsPage']; lang: LanguagePack; run: HostAction
  selectedBrowser: string; onSelectBrowser: (browser: string) => void
}) {
  const [profile, setProfile] = useState('All')
  const [query, setQuery] = useState('')
  const [filter, setFilter] = useState('All')
  const [sort, setSort] = useState('Name')
  const [details, setDetails] = useState<ExtensionItem | null>(null)
  const [selection, setSelection] = useState<Set<string>>(() => new Set())
  const [opening, setOpening] = useState(false)
  const [detailsRef, onDetailsKeyDown] = useFocusTrap<HTMLElement>(Boolean(details))
  const rtl = lang === words.ar
  const items: ExtensionItem[] = page.items || []
  const groups = browserGroups(items, page.browsers || [])
  const activeBrowser = resolveExtensionBrowser(groups, selectedBrowser)
  const browserItems = items.filter(e => e.browser === activeBrowser)
  const profiles = Array.from(new Map(browserItems.map(e => [`${e.browser}\0${e.profile}`, e])).entries())
  const policyManagedCount = browserItems.filter(e => e.isPolicyManaged).length
  const canFilterManaged = policyManagedCount > 0
  const activeProfile = profiles.some(([key]) => key === profile) ? profile : 'All'
  const activeFilter = canFilterManaged ? filter : 'All'
  const searchValue = query.trim().toLocaleLowerCase()
  const filtered = browserItems.filter(e => {
    if (activeProfile !== 'All' && `${e.browser}\0${e.profile}` !== activeProfile) return false
    if (activeFilter === 'Managed' && !e.isPolicyManaged) return false
    const searchable = [e.name, e.desc, e.browser, e.profile, e.id, e.version,
      ...(e.permissions || []), ...(e.optionalPermissions || []), ...(e.hostPermissions || []), ...(e.contentScriptHosts || [])].join(' ').toLocaleLowerCase()
    return !searchValue || searchable.includes(searchValue)
  }).sort((a, b) => sort === 'Version' ? a.version.localeCompare(b.version, undefined, { numeric: true }) || a.name.localeCompare(b.name)
      : a.name.localeCompare(b.name) || a.browser.localeCompare(b.browser) || a.profile.localeCompare(b.profile))
  const listLabel = activeBrowser || lang.browserExtensions
  const countLabel = (count: number) => page.loading ? lang.scanning : page.error ? lang.scanError : page.scanned ? String(count) : lang.notScanned
  const manageable = (item: ExtensionItem) => item.managementCapability === 'Browser' && !item.isPolicyManaged
  const selectable = page.scanned && !page.loading && !page.error ? filtered.filter(manageable) : []
  const selected = selectable.filter(item => selection.has(extensionIdentity(item)))
  const selectedCount = selected.length
  const allSelected = selectable.length > 0 && selectedCount === selectable.length
  const clearSelection = () => setSelection(new Set())
  const openManager = async (targets: ExtensionItem[]) => {
    if (opening || targets.length === 0) return
    setOpening(true)
    try {
      const profiles = new Map<string, ExtensionItem[]>()
      for (const item of targets) {
        const group = profiles.get(item.profile)
        if (group) group.push(item)
        else profiles.set(item.profile, [item])
      }
      for (const [profileName, extensions] of profiles) {
        const ok = await run('openExtensionManager', { browser: extensions[0].browser, profile: profileName, ids: extensions.map(item => item.id) })
        if (!ok) break
      }
    } finally { setOpening(false) }
  }
  const selectBrowser = (browser: string) => {
    if (browser === activeBrowser) return
    clearSelection()
    setProfile('All')
    setFilter('All')
    onSelectBrowser(browser)
  }
  const selectExtension = (id: string, checked: boolean) => {
    setSelection(previous => {
      const next = new Set(previous)
      if (checked) next.add(id)
      else next.delete(id)
      return next
    })
  }
  const permissionLabels: Record<string, string> = rtl ? {
    activeTab: 'علامة التبويب النشطة', tabs: 'علامات التبويب', storage: 'التخزين', scripting: 'تشغيل السكربتات',
    webNavigation: 'تصفح الويب', downloads: 'التنزيلات', history: 'سجل التصفح', bookmarks: 'الإشارات المرجعية',
    cookies: 'ملفات تعريف الارتباط', clipboardRead: 'قراءة الحافظة', clipboardWrite: 'الكتابة إلى الحافظة',
    management: 'إدارة الإضافات', nativeMessaging: 'التواصل مع تطبيقات خارجية', webRequest: 'طلبات الشبكة',
    debugger: 'تصحيح المتصفح', geolocation: 'الموقع الجغرافي', notifications: 'الإشعارات', identity: 'هوية الحساب',
    contentSettings: 'إعدادات المحتوى', proxy: 'إعدادات الوكيل', downloadsOpen: 'فتح التنزيلات', unlimitedStorage: 'تخزين واسع'
  } : {
    activeTab: 'Active tab', tabs: 'Tabs', storage: 'Storage', scripting: 'Script execution',
    webNavigation: 'Web navigation', downloads: 'Downloads', history: 'Browsing history', bookmarks: 'Bookmarks',
    cookies: 'Cookies', clipboardRead: 'Read clipboard', clipboardWrite: 'Write clipboard',
    management: 'Extension management', nativeMessaging: 'Native messaging', webRequest: 'Network requests',
    debugger: 'Browser debugging', geolocation: 'Geolocation', notifications: 'Notifications', identity: 'Account identity',
    contentSettings: 'Content settings', proxy: 'Proxy settings', 'downloads.open': 'Open downloads', unlimitedStorage: 'Extended storage'
  }
  const permissionLabel = (value: string) => permissionLabels[value] || value
  const hostsFor = (extension: ExtensionItem) => [...new Set([...(extension.hostPermissions || []), ...(extension.contentScriptHosts || [])])]
  const isBroadHost = (host: string) => host === '<all_urls>' || host === '*://*/*' || host === 'http://*/*' || host === 'https://*/*'
  const extensionStateLabel = (extension: ExtensionItem) => extension.enabledState === 'Enabled' ? lang.extensionEnabled : extension.enabledState === 'Disabled' ? lang.extensionDisabled : lang.extensionUnknown
  const extensionStateClass = (extension: ExtensionItem) => extension.enabledState === 'Enabled' ? 'enabled' : extension.enabledState === 'Disabled' ? 'disabled' : 'installed'
  const row = (ext: ExtensionItem) => {
    const id = extensionIdentity(ext)
    const checked = manageable(ext) && selection.has(id)
    return <div className={`app-row ext-row${checked ? ' is-selected' : ''}`} key={id}>
      <input type="checkbox" checked={checked} disabled={!manageable(ext) || opening} aria-label={`${lang.selectItem}: ${ext.name} · ${ext.profile}`}
        onChange={event => selectExtension(id, event.currentTarget.checked)} />
      <div className="app-name-cell">
        <button className="extension-name-open" aria-label={`${lang.extensionDetails}: ${ext.name}`} onClick={() => setDetails(ext)}>
          <AppIcon app={{ name: ext.name, icon: ext.icon }} variant="list" />
          <span className="app-name-meta">
            <strong><bdi dir="auto">{ext.name}</bdi></strong>
            <span className="publisher-chip"><bdi dir="ltr">{ext.id}</bdi> · <bdi dir="auto">{ext.profile}</bdi></span>
            <span className="extension-permission-badges">{(ext.permissions || []).slice(0, 2).map(permission => <span className="extension-permission-badge" key={permission}>{permissionLabel(permission)}</span>)}{hostsFor(ext).some(isBroadHost) && <span className="extension-permission-badge broad">{lang.extensionBroadHosts}</span>}</span>
          </span>
        </button>
      </div>
      <div className="cell-dim browser-cell"><BrowserIcon browser={ext.browser} /><div><bdi dir="ltr">{ext.browser}</bdi><small><bdi dir="auto">{ext.profile}</bdi></small></div></div>
      <div className="extension-status-cell"><span className={`extension-status-badge ${extensionStateClass(ext)}`}>{extensionStateLabel(ext)}</span><small><bdi dir="ltr">{ext.version || '—'}</bdi></small>{ext.isPolicyManaged && <small className="extension-policy-label">{lang.extensionManaged}</small>}
        {manageable(ext) && <button className="extension-open-manager" type="button" disabled={opening} title={lang.extensionManageInBrowser}
          aria-label={`${lang.extensionManageInBrowser}: ${ext.name}`} onClick={() => void openManager([ext])}><ExternalLink size={14} /></button>}</div>
    </div>
  }

  return (
    <div className="extensions-page">
      <header className="page-header">
        <div>
          <h1>{lang.browserExtensions} <span className="title-count">({page.error ? lang.scanError : inventoryCount({ ...page, items: browserItems }, lang.notScanned, lang.scanning)})</span></h1>
          <p className="subtitle">{lang.extensionsIntro}</p>
        </div>
        <button className="button quiet" disabled={page.loading} onClick={() => { clearSelection(); void run('scanExtensions') }}>
          {page.loading ? <LoaderCircle size={15} className="spin" /> : <RotateCcw size={15} />}
          {lang.refresh}
        </button>
      </header>

      {page.incomplete && !page.error && <div className="extension-scan-warning" role="status"><CircleAlert size={17} /><span>{lang.extensionScanPartial}</span></div>}
      {groups.length > 0 && <div className="sub-tabs extension-tabs" role="tablist" aria-label={lang.browserExtensions}>
        {groups.map(group => ({ browser: group.browser, count: group.items.length })).map(tab => (
          <button key={tab.browser} role="tab" aria-selected={activeBrowser === tab.browser}
            className={`sub-tab ${activeBrowser === tab.browser ? 'active' : ''}`} onClick={() => selectBrowser(tab.browser)}>
            <BrowserIcon browser={tab.browser} />
            <span><bdi dir="ltr">{tab.browser}</bdi></span>
            <span className="sub-tab-badge">{countLabel(tab.count)}</span>
          </button>
        ))}
      </div>}

      {page.scanned && !page.error && activeBrowser && <div className="extension-toolbar">
        <label className="extension-search"><Search size={15}/><input type="search" aria-label={lang.extensionSearch} value={query} onChange={event => { clearSelection(); setQuery(event.target.value) }} placeholder={lang.extensionSearch}/></label>
        <label className="extension-select"><span>{lang.profiles}</span><select value={activeProfile} onChange={event => { clearSelection(); setProfile(event.target.value) }}><option value="All">{lang.allProfiles}</option>{profiles.map(([key, item]) => <option key={key} value={key}>{item.profile}</option>)}</select></label>
        <label className="extension-select"><span>{lang.extensionSort}</span><select value={sort} onChange={event => setSort(event.target.value)}><option value="Name">{lang.extensionSortName}</option><option value="Version">{lang.extensionSortVersion}</option></select></label>
        <div className="extension-filter-bar"><button className={activeFilter === 'All' ? 'selected' : ''} onClick={() => { if (activeFilter !== 'All') clearSelection(); setFilter('All') }}>{lang.extensionFilterAll}</button>{canFilterManaged && <button className={activeFilter === 'Managed' ? 'selected' : ''} onClick={() => { if (activeFilter !== 'Managed') clearSelection(); setFilter('Managed') }}>{lang.extensionFilterManaged} <bdi dir="ltr">{policyManagedCount}</bdi></button>}</div>
      </div>}

      <section className="apps-surface extensions-surface" key={activeBrowser}>
          <div className="table-head ext-table-head">
          <input type="checkbox" checked={allSelected} disabled={selectable.length === 0 || opening} aria-label={lang.selectAllExtensions} title={lang.selectAllExtensions}
            ref={input => { if (input) input.indeterminate = selectedCount > 0 && !allSelected }}
            onChange={event => setSelection(new Set(event.currentTarget.checked ? selectable.map(extensionIdentity) : []))} />
          <div className="head-app-name">{listLabel} ({countLabel(filtered.length)})</div><div>{lang.browser} / {lang.profiles}</div><div>{lang.extensionStatus} / {lang.version}</div>
        </div>

        {page.loading ? (
          <div className="extension-skeleton" aria-label={lang.scanning}><SkeletonRows /></div>
        ) : page.error ? (
          <div className="empty-state extension-error"><CircleAlert size={34} /><strong>{lang.scanError}</strong><p>{page.error}</p><button className="button quiet" onClick={() => void run('scanExtensions')}>{lang.retryScan}</button></div>
        ) : filtered.length === 0 ? (
          <div className="empty-state">
            <Puzzle size={36} className="text-muted" />
            <strong>{page.scanned ? groups.length === 0 ? lang.extensionNoBrowsersFound : (query || activeProfile !== 'All' || activeFilter !== 'All') ? lang.extensionSearchEmpty : lang.noExtensionsView : lang.notScanned}</strong>
          </div>
        ) : (
          <div className="ext-list">
            {filtered.map(row)}
          </div>
        )}
        {selectedCount > 0 && <SelectionBar count={selectedCount} label={lang.selectedExtensions} lang={lang} clear={clearSelection}
          action={<button className="button primary" disabled={opening} onClick={() => void openManager(selected)}><ExternalLink size={15} />{lang.extensionManageInBrowser}</button>} />}
      </section>
      {details && <div className="extension-detail-backdrop" onClick={() => setDetails(null)}><aside ref={detailsRef} onKeyDown={onDetailsKeyDown} tabIndex={-1} className="extension-detail-drawer" role="dialog" aria-modal="true" aria-label={lang.extensionDetails} onClick={event => event.stopPropagation()}>
        <div className="extension-detail-head"><div className="extension-detail-title"><AppIcon app={{name: details.name, icon: details.icon}} variant="list"/><div><h2><bdi dir="auto">{details.name}</bdi></h2><span><BrowserIcon browser={details.browser}/><bdi dir="ltr">{details.browser}</bdi> · <bdi dir="auto">{details.profile}</bdi></span></div></div><button className="button quiet icon-button" aria-label={lang.close} onClick={() => setDetails(null)}><X size={16}/></button></div>
        <div className="extension-detail-scroll extension-detail-compact">
          {manageable(details) && <section className="extension-detail-section"><h3>{lang.extensionManagement}</h3>
            <p>{lang.extensionBrowserManagementNote}</p><button className="button primary" disabled={opening || page.loading} onClick={() => void openManager([details])}><ExternalLink size={15} />{lang.extensionManageInBrowser}</button>
          </section>}
          <section className="extension-detail-section"><h3>{lang.extensionOverview}</h3><div className="extension-summary-grid"><div><span>{lang.version}</span><bdi dir="ltr">{details.version || '—'}</bdi></div><div><span>{lang.extensionStatus}</span><strong className={`extension-status-badge ${extensionStateClass(details)}`}>{extensionStateLabel(details)}</strong></div>{details.isPolicyManaged && <div><span>{lang.extensionManaged}</span><strong>{lang.extensionManaged}</strong></div>}</div>{details.desc && <p className="extension-description">{details.desc}</p>}</section>
          <section className="extension-detail-section"><h3>{lang.extensionPermissions}</h3>{extensionPermissionImpact(details).broadSiteAccess && <p className="extension-impact-note"><Info size={14}/>{lang.extensionBroadHosts}</p>}<PermissionSection title={lang.extensionSensitivePermissions} values={extensionPermissionImpact(details).sensitivePermissions} label={permissionLabel}/><details className="extension-advanced-details"><summary>{lang.extensionPermissionDetails}</summary><PermissionSection title={lang.extensionApiPermissions} values={details.permissions || []} label={permissionLabel}/><PermissionSection title={lang.extensionOptionalPermissions} values={details.optionalPermissions || []} label={permissionLabel}/><PermissionSection title={lang.extensionHostPermissions} values={hostsFor(details)} label={permissionLabel}/><PermissionSection title={lang.extensionOptionalHostPermissions} values={details.optionalHostPermissions || []} label={permissionLabel}/><PermissionSection title={lang.extensionContentScriptHosts} values={details.contentScriptHosts || []} label={permissionLabel}/><p className="extension-permission-caution">{lang.extensionPermissionCaution}</p></details></section>
          <details className="extension-advanced-details extension-technical-details"><summary>{lang.extensionIdentity}</summary><DetailField label={lang.extensionId || 'Extension ID'} value={details.id} mono/><DetailField label={lang.extensionInstallLocation} value={details.installationLocation} mono/><DetailField label={lang.extensionInstallationSource} value={details.installationSource === 'Policy-managed' ? lang.extensionManaged : lang.extensionNoSourceEvidence}/></details>
        </div>
      </aside></div>}
    </div>
  )
}

function DetailField({label,value,mono=false}:{label:string;value:string;mono?:boolean}) { return <div className={`extension-detail-field ${mono?'mono':''}`}><span>{label}</span><bdi dir={mono?'ltr':'auto'}>{value || '—'}</bdi></div> }
function PermissionSection({title,values,label}:{title:string;values:string[];label:(value:string)=>string}) { if (!values.length) return null; return <div className="extension-permission-section"><h4>{title}</h4><div className="extension-permission-list">{values.map(value=><span className="extension-permission-badge" key={value} title={value}><bdi dir="auto">{label(value)}</bdi></span>)}</div></div> }

// ---------------- APP DETAILS / PROGRESS / RESIDUAL DIALOGS ----------------
function DetailsDialog({ app, labels, lang, run, close, sharedDetailsId = '' }: { app: AppItem; labels: Labels; lang: LanguagePack; run: HostAction; close: () => void; sharedDetailsId?: string }) {
  const [dialogRef, onDialogKeyDown] = useFocusTrap<HTMLDivElement>(true)
  return (
    <div className="modal-backdrop">
      <div ref={dialogRef} onKeyDown={onDialogKeyDown} tabIndex={-1} className="modal details-modal" role="dialog" aria-modal="true" aria-label={lang.details}>
        <ModalHeader closeLabel={lang.close} icon={<AppWindow />} title={lang.details} close={close} />
        <div className="details-content">
          <div className="details-app">
            <AppIcon app={app} variant="details" sharedTransition={sharedDetailsId === app.id} />
            <div><h3><bdi dir="auto">{app.name}</bdi></h3><span><bdi dir="auto">{app.publisher || localizeText('Unknown', lang === words.ar ? 'ar' : 'en')}</bdi></span></div>
          </div>
          <div className="detail-grid">
            <Detail label={labels.detailsVersionLabel || lang.version} value={app.version || '—'} />
            <Detail label={labels.architectureLabel || (lang === words.ar ? 'المعمارية' : 'Architecture')} value={app.architecture} />
            <Detail label={labels.installerEngineLabel || (lang === words.ar ? 'محرك التثبيت' : 'Engine')} value={app.installerType} />
            <Detail label={labels.estimatedSizeLabel || lang.size} value={app.size} />
            <Detail label={labels.installDateLabel || lang.installDate} value={app.installDate} />
            <Detail label={lang === words.ar ? 'المصدر' : 'Source'} value={app.source} />
          </div>
          {app.canUninstall === false && <Detail label={lang.removalBlocked} value={lang.removalBlockedReason} />}
          <Detail label={labels.installLocationLabel || (lang === words.ar ? 'مسار التثبيت' : 'Install Location')} value={app.installLocation} mono />
          <Detail label={labels.registryKeyLabel || (lang === words.ar ? 'مفتاح السجل' : 'Registry Key')} value={app.registryKey} mono />
          <Detail label={labels.uninstallCommandLabel || (lang === words.ar ? 'أمر إلغاء التثبيت' : 'Uninstall Command')} value={app.uninstallCommand} mono />
        </div>
        <div className="modal-actions">
          {app.canUninstall === false && <button className="button quiet" onClick={() => void run('openWindowsAppsSettings')}><ExternalLink size={15} />{lang.windowsAppsSettings}</button>}
          <button className="button quiet" onClick={close}>{labels.closeLabel || lang.close}</button>
        </div>
      </div>
    </div>
  )
}

function Detail({ label, value, mono = false }: { label: string; value: string; mono?: boolean }) {
  return (
    <div className={`detail-field ${mono ? 'mono' : ''}`}>
      <span>{label}</span>
      <strong dir={mono || /^[\d\s.:/−-]+$/.test(value || '') ? 'ltr' : 'auto'} title={value}>{value || '—'}</strong>
    </div>
  )
}

export function ProgressDialog({ op, lang, run }: { op: State['appsPage']['operation']; lang: LanguagePack; run: HostAction }) {
  const [dialogRef, onDialogKeyDown] = useFocusTrap<HTMLDivElement>(true)
  const [stopPending, setStopPending] = useState(false)
  const [reviewRequest, setReviewRequest] = useState<string | null>(null)
  const reviewPhase = `${op.review?.queueId || ''}:${Boolean(op.review?.recovered)}`
  const reviewPending = reviewRequest === reviewPhase
  const [ackConsent, setAckConsent] = useState(false)
  const stopping = stopPending || op.stopRequested
  const attention = op.needsReview
  const done = !op.isRunning
  const ar = lang === words.ar
  const scanning = op.operationState === 'ScanningResiduals'
  const finishing = op.isRunning && op.operationState === 'Completed' && op.state === 'Succeeded'
  const summary = queueProgress(op)
  const rows = op.queueItems?.length ? op.queueItems : (op.results || []).map(item => ({
    ...item, state: item.state === 'Succeeded' ? 'Completed' : item.state === 'NeedsAttention' ? 'NeedsUserAttention' : item.state === 'Skipped' ? 'Cancelled' : item.state
  }))
  const batch = (op.total || rows.length) > 1
  const current = op.app || rows.find(item => item.state === 'Running')?.app || rows[0]?.app
  const steam = /(?:^|\\)Steam App \d+$/i.test(current?.registryKey || '')
  const verifyingSteam = steam && op.isRunning && op.operationState === 'Verifying' && !stopping && !attention
  const pendingLauncher = attention && op.failureCode === 'LauncherCompletedRemovalPending'
  const index = rows.findIndex(item => item.app.id === current?.id) + 1
  const total = op.total || rows.length
  const stateLabel = (state?: string) => lang.stages[state as keyof typeof lang.stages]
  const registration = op.review?.registrationState
  const registrationText = registration === 'Present' ? lang.registrationPresent : registration === 'Absent'
    ? lang.registrationAbsent : registration === 'Unknown' ? lang.registrationUnknown : lang.registrationNotChecked
  const title = attention ? (ar ? 'الإزالة غير مؤكدة' : 'Uninstall unconfirmed') : done ? lang.results : lang.running
  const complete = done && !attention
  const removed = op.successful || 0
  const resultText = ar ? `تمت إزالة ${removed} من ${total}` : `Removed ${removed} of ${total}`
  const incompleteCounts = [[ar ? 'جزئي' : 'Partial', op.partial], [lang.failed, op.failed], [lang.skipped, op.skipped]]
    .filter(([, count]) => count).map(([label, count]) => label + ' ' + count).join(' · ')
  const resultHeading = op.state === 'Stopped' ? lang.queueStopped : op.state === 'CriticalFailure' ? lang.queueCritical
    : removed === total && total > 0 ? lang.complete : lang.results
  const stage = verifyingSteam ? (ar ? 'بانتظار تأكيد الإزالة من Steam' : 'Waiting for Steam to confirm removal') : attention ? title : scanning ? lang.scanLeftovers : op.preparingProtection ? op.protectionStage
    : stopping ? lang.stopRequesting : finishing ? lang.complete : stateLabel(op.operationState) || lang.running
  const ack = async () => {
    if (!ackConsent || !op.review?.canAcknowledge) return
    setReviewRequest(reviewPhase)
    if (!await run('acknowledgeQueueReview', { queueId: op.review.queueId, acknowledged: true, prepareRemaining: Boolean(op.review.prepareRemainingLabel) })) setReviewRequest(null)
  }
  const requestStop = async () => {
    if (stopping) return
    setStopPending(true)
    if (!await run('stopBatch')) setStopPending(false)
  }
  if (op.restorePromptId) {
    const choose = (choice: 'Retry' | 'Cancel' | 'Continue') => run('resolveRestore', { promptId: op.restorePromptId, choice })
    const ar = lang === words.ar
    const heading = ar ? 'توقّفت الإزالة قبل تشغيل أي مزيل' : 'Uninstall paused before launch'
    return <div className="modal-backdrop high-layer"><section ref={dialogRef} onKeyDown={onDialogKeyDown} tabIndex={-1}
      className="modal settings-modal" role="alertdialog" aria-modal="true" aria-label={heading}>
      <h2>{heading}</h2><p>{op.restoreReason}</p>
      <div className="modal-actions">
        <button className="button quiet" onClick={() => void choose('Cancel')}>{lang.cancel}</button>
        <button className="button primary" onClick={() => void choose('Retry')}>{op.restoreUnresolved ? (ar ? 'تحقق من نتيجة المحاولة' : 'Check attempt status') : lang.retry}</button>
        {!op.restoreUnresolved && <button className="button quiet" onClick={() => void choose('Continue')}>{ar ? 'أوافق على الإزالة دون نقطة استعادة' : 'Continue without a restore point'}</button>}
      </div>
    </section></div>
  }
  const queueRows = <div className="ud-list">{rows.map(item =>
    <div className="ud-row" data-state={item.state} key={item.operationId || item.app.id}>
      <AppIcon app={item.app} variant="small" fallbackLabel={lang.iconUnavailable} />
      <bdi>{item.app.name}</bdi><small>{stateLabel(item.state) || lang.attention}</small>
    </div>)}</div>
  return <div className="modal-backdrop high-layer" dir={ar ? 'rtl' : 'ltr'}>
    <div className="ud-dialog" role="dialog" aria-modal="true" aria-label={title} tabIndex={-1} ref={dialogRef} onKeyDown={onDialogKeyDown}>
      <FlowHeader title={complete ? lang.results : batch ? lang.queueItems : lang.uninstall} />
      <div className="ud-body">
        {op.preview && <small>{ar ? 'معاينة ببيانات تجريبية' : 'Synthetic preview'}</small>}
        <div className="ud-identity">
          {(!complete || !batch) && current ? <AppIcon app={current} variant="list" fallbackLabel={lang.iconUnavailable} />
            : <span className="ud-symbol">{removed === total && total > 0 ? <CircleCheck /> : <LayoutGrid />}</span>}
          <div><h2>{(!complete || !batch) && current ? <bdi>{current.name}</bdi> : complete ? resultHeading : title}</h2>
          {(!complete || !batch) && current?.publisher && !/^(unknown|غير معروف)$/i.test(current.publisher) && <small><bdi>{current.publisher}</bdi></small>}</div>
        </div>
        <section className="ud-phase" data-outcome={complete ? op.state : undefined}>
          <div className="ud-status"><strong role="status" className={attention ? 'ud-wait' : ''}>{complete ? (batch ? resultText : resultHeading) : stage}</strong>
            {op.elapsed && <small><Clock3 size={14}/>{lang.elapsed} <bdi dir="ltr">{op.elapsed}</bdi></small>}</div>
          {!complete && <div className="ud-track" role="progressbar" aria-label={batch ? lang.queueCompletion : lang.current}
            aria-valuenow={batch && !scanning && !attention ? summary.percent : undefined}
            aria-valuetext={batch && !attention && !scanning ? undefined : stage} data-mode={attention ? 'wait' : batch && !scanning ? 'batch' : 'stage'}>
            <span style={{width: batch && !attention && !scanning ? summary.percent + '%' : attention ? '67%' : scanning ? '75%' : op.preparingProtection ? '25%' : '50%'}} /></div>}
          {verifyingSteam && <p>{ar ? 'إذا طلب Steam تأكيد الإزالة، وافق من داخل Steam. سيُعاد التحقق تلقائيًا.' : 'Confirm removal in Steam if prompted. Verification will repeat automatically.'}</p>}
          {steam && attention && registration === 'Present' ? <p>{ar ? 'ما زالت اللعبة مسجّلة في Windows. راجع Steam ثم اضغط إعادة التحقق. لن يُعاد تشغيل الإزالة.' : 'Windows still lists the game. Check Steam, then retry verification. The uninstall command will not run again.'}</p>
            : attention ? <p>{registration === 'Present' ? (ar ? 'ما زال Windows يعرض البرنامج كمثبّت. يمكنك إعادة التحقق من حالته.' : 'Windows still lists this app as installed. You can check its status again.') : registrationText}</p>
            : !complete && batch && index > 0 ? <p>{ar ? 'البرنامج الحالي' : 'Current app'} <bdi dir="ltr">{index}/{total}</bdi></p>
            : complete && !batch && <p>{resultText}</p>}
          {complete && op.failureCode === 'VendorDependenciesInstalled' && <p>{lang.vendorDependenciesInstalled}</p>}
          {complete && rows.length === 1 && rows[0].state !== 'Completed' && <p>{stateLabel(rows[0].state)}</p>}
          {op.protectionWarning && <p role="alert">{op.protectionWarning}</p>}
        </section>
        {batch && rows.length > 0 && (complete ? queueRows : <details><summary>{lang.queueItems} ({rows.length})</summary>{queueRows}</details>)}
        {complete && op.residual && (op.residual.deletionAttempted || op.residual.deletedCount || op.residual.failedCount || op.residual.skippedCount) ?
          <p>{lang.residualDeleted} {op.residual.deletedCount || 0} · {lang.residualSkipped} {op.residual.skippedCount || 0} · {lang.residualDeleteFailed} {op.residual.failedCount || 0}</p> : null}
        {complete && !op.residual?.summary?.length && <p>{lang.residuals} · {ar ? 'لم يُجرَ الفحص' : 'Not scanned'}</p>}
        {complete && batch && incompleteCounts && <p>{incompleteCounts}</p>}
        {complete && !batch && op.residual?.summary?.map(group => <p key={group.id}>{group.status}</p>)}
        <details className="ud-diag"><summary>{lang.queueDiagnostics}</summary>
          <div className="ud-notes">
          {!pendingLauncher && [...new Set([op.stage, op.status, op.errorDetails])].filter(Boolean).map(line => <p key={line}>{line}</p>)}
          {attention && <p>{registrationText} · {lang.verifiedProgress} <bdi dir="ltr">{removed}/{total} · {verifiedQueuePercent(op)}%</bdi></p>}
          {op.failureCode && op.failureCode !== 'None' && <code>{op.failureCode}</code>}
          {op.exitCode != null && <p>{lang.exitCodeLabel} <bdi dir="ltr">{op.exitCode}</bdi></p>}
          {rows.map(item => { if (pendingLauncher && !item.hasAppxLog) return null
            const info = queueFailureInfo(item, ar ? 'ar' : 'en')
            const advice = uninstallFailureAdvice(info.code, ar)
            return <div key={item.operationId || item.app.id}>{(info.reason || info.code || info.exitCode != null) && <p><bdi>{item.app.name}</bdi> · {info.reason} <bdi>{info.code}</bdi> {info.exitCode != null && <>{lang.exitCodeLabel} <bdi dir="ltr">{info.exitCode}</bdi></>}</p>}
              {advice && <p>{advice}</p>}
              {item.hasAppxLog && item.operationId && <button className="button quiet" aria-label={lang.openAppxLog + ' · ' + item.app.name} onClick={() => void run('openAppxLog', { operationId: item.operationId })}>{lang.openAppxLog}</button>}</div> })}
          {attention && <p>{lang.queueHistoryHint}</p>}
          {op.review?.recovered && <QueueReviewPanel review={op.review} lang={lang} />}
          {complete && op.residual?.summary?.length ? <ResidualScanSummary residual={op.residual} lang={lang} /> : null}
          {op.logs?.length > 0 && <details><summary>{ar ? 'سجل التشغيل الأصلي' : 'Original operation log'}</summary><pre>{op.logs.join('\n')}</pre></details>}
          {complete && <button className="button quiet" onClick={async () => { if (await run('closeProgress')) void run('navigate', {target:'History'}) }}>{lang.uninstallHistory}</button>}
          {complete && op.canOpenSystemRestore && <button className="button quiet" onClick={() => void run('openSystemRestore')}>{op.openSystemRestore}</button>}
          </div>
        </details>
        {attention && op.review?.recovered && op.review.canAcknowledge && <details><summary>{lang.pendingReview}</summary>
          <div className="ud-notes"><label><input type="checkbox" data-testid="review-ack-consent" checked={ackConsent} onChange={e=>setAckConsent(e.target.checked)} /> {lang.ackConsent}</label>
          <button className="button quiet" data-testid="queue-acknowledge" disabled={!ackConsent || op.retrying || reviewPending} onClick={() => void ack()}>{op.review.prepareRemainingLabel || lang.acknowledgeUnresolved}</button></div></details>}
      </div>
      <footer className="ud-actions">
        {attention ? <><button className="button primary" data-testid="queue-retry-verification" disabled={op.retrying || reviewPending} onClick={() => void run('retryQueueVerification')}><RefreshCw size={15}/>{lang.retryVerification}</button>
          <button className="button quiet" data-testid="queue-review-stop" disabled={reviewPending} onClick={async () => {setReviewRequest(reviewPhase); if (!await run('reviewQueue')) setReviewRequest(null)}}>{reviewPending ? lang.stopRequesting : op.review?.recovered ? lang.keepPending : lang.stopAndReview}</button></>
          : complete ? <><button className="button primary" onClick={() => void run('closeProgress')}>{lang.close}</button>
          {op.residual?.canReview && <button className="button quiet" onClick={() => void run('openResidualReview')}>{lang.residualTitle}</button>}</>
          : <><button className="button quiet stop-queue" disabled={stopping || finishing} onClick={() => void requestStop()}>{stopping ? lang.stopRequesting : scanning ? (ar ? "إلغاء الفحص" : "Cancel scan") : lang.stopAfterCurrent}</button>
          {op.canCancelCurrent && <button className="button quiet" onClick={() => void run('cancelProgress')}>{op.cancelCurrentLabel || lang.cancelCurrent}</button>}</>}
      </footer>
    </div>
  </div>
}
function FlowHeader({title}: {title:string}) {
  return <header className="ud-header"><span><img src={productIcon} alt="" width="20" height="20"/><bdi>Uninstaller 77</bdi></span><small>{title}</small></header>
}
function QueueReviewPanel({ review, lang }: { review: NonNullable<State['appsPage']['operation']['review']>; lang: LanguagePack }) {
  return <section className="queue-review-evidence" aria-label={lang.pendingReview}>
    <h3>{lang.pendingReview}</h3><p>{review.reason}</p>
    <dl><dt>{lang.originalQueue}</dt><dd><bdi dir="ltr">{review.queueId}</bdi></dd>
      {review.detectedAt && <><dt>{lang.interruptionDetected}</dt><dd><bdi dir="ltr">{review.detectedAt}</bdi></dd></>}
      <dt>{lang.originalCreated}</dt><dd><bdi dir="ltr">{review.createdAt || '—'}</bdi></dd></dl>
    {review.items?.map(item => <article key={item.operationId}>
      <strong><bdi dir="auto">{item.name}</bdi></strong>
      <div>{lang.originalOperation}: <bdi dir="ltr">{item.operationId}</bdi></div>
      <div>{lang.lastKnownState}: {lang.stages[item.lastState as keyof typeof lang.stages] || item.lastState}</div>
      {item.appId !== item.registryKey && <code dir="ltr">{item.appId}</code>}<code dir="ltr">{item.registryKey || item.source}</code>
      <div>{lang.registeredCommand}</div><code dir="ltr">{item.registeredCommand || '—'}</code>
      <div>{lang.lastEvidenceTime}: <bdi dir="ltr">{item.finishedAt || item.startedAt || '—'}</bdi></div>
      {item.lastState !== 'NotStarted' && <p dir="auto">{item.evidence?.includes('LauncherCompletedRemovalPending') ? (lang === words.ar ? 'انتهى المشغّل ولم تتأكد الإزالة.' : 'Launcher exited. Removal remains unconfirmed.') : item.evidence || lang.noRecordedEvidence}</p>}
      {item.exitCode != null && <code dir="ltr">{lang.exitCodeLabel} {item.exitCode}</code>}
    </article>)}
    {review.observation && <pre dir="auto">{review.observation}</pre>}
  </section>
}

function InventoryLoading({ stage, lang }: { stage: string; lang: LanguagePack }) {
  return <div className="inventory-loading" role="status" aria-live="polite"><div className="inventory-orbit"><img src={productIcon} alt="" /><span /></div><h2>{lang.inventoryTitle}</h2><p>{lang.stages[stage as keyof typeof lang.stages] || lang.inventoryHint}</p><small>{lang.inventoryHint}</small></div>
}

function formatImpactSize(kb: number) {
  if (!kb) return '—'
  return kb >= 1048576 ? (kb / 1048576).toFixed(1) + ' GB' : kb >= 1024 ? (kb / 1024).toFixed(1) + ' MB' : kb + ' KB'
}

function uninstallFailureAdvice(code: string, ar: boolean) {
  const advice: Record<string, [string, string]> = {
    UacDenied: ['Retry only if you approve the Windows permission prompt.', 'أعد المحاولة إذا وافقت على طلب صلاحيات Windows.'],
    InsufficientPrivileges: ['Check your account permissions before retrying.', 'راجع صلاحيات حسابك قبل إعادة المحاولة.'],
    ElevationRequired: ['Check your account permissions before retrying.', 'راجع صلاحيات حسابك قبل إعادة المحاولة.'],
    MsiBusy: ['Wait for the other Windows Installer operation to finish.', 'انتظر انتهاء عملية Windows Installer الأخرى.'],
    MsiSourceUnavailable: ['Locate the original installation source or contact the publisher.', 'ابحث عن مصدر التثبيت الأصلي أو تواصل مع الناشر.'],
    MissingExecutable: ['Check the publisher’s repair options or reinstall the same version before retrying.', 'راجع خيارات الإصلاح لدى الناشر أو أعد تثبيت الإصدار نفسه قبل المحاولة.'],
    RemovalNotObserved: ['Check the publisher’s application, then use verification again. The uninstall command will not be repeated.', 'راجع تطبيق الناشر ثم أعد التحقق. لن يُعاد تشغيل أمر الإزالة.'],
    RegistrationUnavailable: ['The current registration could not be matched. Refresh inventory and review the product identity before taking further action.', 'تعذر مطابقة التسجيل الحالي. حدّث قائمة البرامج وراجع هوية المنتج قبل اتخاذ إجراء آخر.'],
    LauncherCompletedRemovalPending: ['Check the publisher’s launcher, then verify again. The uninstall command will not be repeated.', 'راجع مشغّل الناشر ثم أعد التحقق. لن يُعاد تشغيل أمر الإزالة.'],
    NeedsUserAttention: ['Review the publisher’s prompt and verify the current installation state.', 'راجع طلب الناشر وتحقق من حالة التثبيت الحالية.'],
    RestartPending: ['Save your work and restart Windows before checking again.', 'احفظ عملك وأعد تشغيل Windows قبل التحقق مجددًا.'],
    VendorDependenciesInstalled: ['Review installed products from this publisher before retrying.', 'راجع المنتجات المثبتة من هذا الناشر قبل إعادة المحاولة.']
  }
  return advice[code]?.[ar ? 1 : 0] || ''
}

function UninstallConfirmation({ items, lang, protectDefault = false, close, execute }: {
  items: AppItem[]; lang: LanguagePack; protectDefault?: boolean; close: () => void
  execute: (options: { protect: boolean; review: boolean }) => Promise<boolean>
}) {
  const [starting, setStarting] = useState(false)
  const [protect, setProtect] = useState(protectDefault)
  const [review, setReview] = useState(true)
  const [dialogRef, onDialogKeyDown] = useFocusTrap<HTMLDivElement>(true)
  const ar = lang === words.ar
  const title = items.length > 1
    ? (ar ? `هل تريد إلغاء تثبيت البرامج المحددة (${items.length})؟` : `Are you sure you want to uninstall the selected ${items.length} programs?`)
    : lang.confirmOne
  const app = items[0]
  return <div className="modal-backdrop" dir={ar ? 'rtl' : 'ltr'}><div ref={dialogRef} onKeyDown={onDialogKeyDown} tabIndex={-1} className="ud-dialog" data-flow="confirmation" role="dialog" aria-modal="true" aria-label={title}>
    <FlowHeader title={lang.confirmTitle} />
    <div className="ud-body">
      {items.length === 1 && app ? <div className="ud-identity"><AppIcon app={app} variant="list" fallbackLabel={lang.iconUnavailable}/><div><h2><bdi>{app.name}</bdi></h2><small><bdi>{app.publisher}</bdi></small></div></div>
        : <details open><summary>{lang.queueItems} ({items.length})</summary><div className="ud-list">{items.map(item => <div className="ud-row" key={item.id}><AppIcon app={item} variant="small"/><bdi>{item.name}</bdi></div>)}</div></details>}
      <p>{title}</p>
      <div className="ud-impact">
        <strong>{ar ? 'أثر الإزالة المتوقع' : 'Expected removal impact'}</strong>
        <p>{ar ? 'البرامج المحددة' : 'Selected programs'} · {items.length}</p>
        <p>{ar ? 'حجم التثبيت المسجل' : 'Reported installation size'} · {formatImpactSize(items.reduce((sum, item) => sum + Math.max(0, item.sizeKb || 0), 0))}</p>
        {items.some(item => !item.sizeKb) && <small>{ar ? 'بعض الأحجام غير معروفة.' : 'Some sizes are unknown.'}</small>}
        <small>{ar ? 'قد تبقى إعدادات أو ملفات شخصية. تُراجع المخلفات بعد الإزالة إذا اخترت ذلك.' : 'Settings or personal files may remain. Leftovers are reviewed after removal if enabled.'}</small>
        {items.filter(item => item.uninstallGuidance).slice(0, 4).map(item => <p key={item.id}><bdi>{item.name}</bdi> · {item.uninstallGuidance}</p>)}
      </div>
      <div className="ud-options">
      <label className="option-row"><input type="checkbox" checked={protect} disabled={starting} onChange={event => setProtect(event.target.checked)} />
        {ar ? 'إنشاء نقطة استعادة قبل الإزالة' : 'Create a restore point before uninstall'}
      </label>
      <label className="option-row"><input type="checkbox" checked={review} disabled={starting} onChange={event => setReview(event.target.checked)} />
        {lang.scanAfterShort}
      </label>
    </div>
    </div><div className="ud-actions"><button className="button quiet" disabled={starting} onClick={close}>{lang.cancel}</button>
      <button className="button primary" disabled={starting || !items.length} onClick={async () => {
        setStarting(true)
        if (!await execute({ protect, review })) setStarting(false)
      }}>{starting && <LoaderCircle size={16} className="spin" />}{lang.uninstall}</button>
    </div>
  </div></div>
}

export function UnregisteredDialog({ review, lang, run }: { review: NonNullable<State['appsPage']['unregistered']>; lang: LanguagePack; run: HostAction }) {
  const [consent, setConsent] = useState(false)
  const [pending, setPending] = useState(false)
  const [dialogRef, onDialogKeyDown] = useFocusTrap<HTMLDivElement>(true)
  const t = lang.unregistered
  const busy = pending || review.busy
  const deleted = review.state === 'Deleted', restored = review.state === 'Restored', incomplete = review.state === 'DeleteIncomplete'
  const size = (bytes: number) => bytes >= 1024 ** 3 ? `${(bytes / 1024 ** 3).toFixed(2)} GB` : bytes >= 1024 ** 2 ? `${(bytes / 1024 ** 2).toFixed(1)} MB` : `${Math.ceil((bytes || 0) / 1024)} KB`
  const errorText = unregisteredErrorText(String(review.error || ''), lang === words.ar ? 'ar' : 'en') || t.error
  const action = async (op: HostOperation) => { setPending(true); try { await run(op, { planId: review.planId, acknowledged: consent, permanent: true }) } finally { setPending(false) } }
  return <div className="modal-backdrop high-layer" dir={lang === words.ar ? 'rtl' : 'ltr'}>
    <div ref={dialogRef} onKeyDown={onDialogKeyDown} tabIndex={-1} className="modal unregistered-modal" role="dialog" aria-modal="true" aria-label={t.title}>
      <ModalHeader title={t.title} icon={<Package />} closeLabel={lang.close} close={busy ? undefined : () => void run('closeUnregistered')} />
      <div className="unregistered-body">
        {['Scanning', 'Restoring', 'Deleting'].includes(review.state) ? <div className="unregistered-loading" role="status"><LoaderCircle className="spin" size={28} /><div><strong>{review.state === 'Restoring' ? t.restoring : review.state === 'Deleting' ? t.deleting : t.scanning}</strong>{review.state === 'Scanning' && <p>{t.scanningHint}</p>}{review.state === 'Deleting' && <p>{t.deletedFiles} <bdi dir="ltr">{review.deletedFiles || 0}/{review.deletionTotal || review.count || 0}</bdi></p>}</div></div> : <>
          {review.app && <div className="unregistered-app"><AppIcon app={review.app} variant="list" fallbackLabel={lang.iconUnavailable} /><div><h3><bdi dir="auto">{review.app.name}</bdi></h3><small>{t.subtitle}</small></div></div>}
          {review.fromBackup && <p className="unregistered-preserved">{t.storedNotice}</p>}
          {deleted || restored || incomplete ? <div className="unregistered-status" role="status"><Info size={22} /><div><strong>{restored ? t.restored : deleted ? t.deleted : t.incomplete}</strong><p>{restored ? t.restoreHint : deleted ? t.deletedHint : t.incompleteHint}</p></div></div> : <p>{review.state === 'Unsupported' ? t.unsupportedHint : t.explanation}</p>}
          {(deleted || incomplete) && <p>{t.deletedFiles} <bdi dir="ltr">{review.deletedFiles || 0}/{review.count || 0}</bdi>{incomplete && <> · {t.remainingFiles} <bdi dir="ltr">{(review.remainingFiles ?? -1) >= 0 ? review.remainingFiles : '—'}</bdi>{(review.unverifiedMissingFiles ?? 0) > 0 && <> · {t.unverifiedMissing} <bdi dir="ltr">{review.unverifiedMissingFiles}</bdi></>}</>}</p>}
          {incomplete && review.pendingPath && <dl className="unregistered-paths"><dt>{t.pendingPath}</dt><dd><bdi dir="ltr">{review.pendingPath}</bdi></dd></dl>}
          {review.root && <dl className="unregistered-paths"><div><dt>{t.scope}</dt><dd><bdi dir="ltr">{review.root}</bdi></dd></div><div><dt>{t.executable}</dt><dd><bdi dir="ltr">{review.target}</bdi></dd></div></dl>}
          {review.planId && <><div className="unregistered-metrics"><span>{t.files}<bdi dir="ltr">{review.count}</bdi></span><span>{t.size}<bdi dir="ltr">{size(review.bytes)}</bdi></span><span>{t.package}<bdi dir="ltr">{review.kind === 'ElectronBundle' ? 'Electron' : 'EXE'}</bdi></span></div>
            <p className="unregistered-preserved">{t.preserved}</p>
            {review.state === 'Review' && <details className="unregistered-files"><summary>{t.preview}</summary><div className="unregistered-file-list">{(review.files || []).map(file => <div key={file.path}><bdi dir="ltr">{file.path}</bdi><bdi dir="ltr">{size(file.bytes)}</bdi></div>)}</div>{review.count > 200 && <p className="unregistered-note">{t.more}</p>}</details>}
          </>}
          {review.error && <div className="unregistered-error" role="alert"><p>{errorText}</p><details className="unregistered-technical"><summary>{t.diagnostics}</summary><code dir="ltr">{review.error}</code></details></div>}
          {(review.state === 'Review' || incomplete && review.canRetryDelete) && <label className="unregistered-consent"><input data-testid="unregistered-consent" type="checkbox" checked={consent} disabled={busy} onChange={event => setConsent(event.target.checked)} />{t.consent}</label>}
          <small className="unregistered-note">{t.historyNote}</small>
        </>}
      </div>
      <div className="modal-actions"><button className="button quiet" disabled={busy} onClick={() => void run('closeUnregistered')}>{lang.close}</button>
        {review.state === 'Review' && <button data-testid="unregistered-confirm" className="button primary" disabled={busy || !consent} onClick={() => void action('confirmUnregistered')}>{busy ? <LoaderCircle className="spin" size={16} /> : <Package size={16} />}{t.action}</button>}
        {incomplete && review.canRetryDelete && <button data-testid="unregistered-retry-delete" className="button primary" disabled={busy || !consent} onClick={() => void action('retryUnregisteredDelete')}><RefreshCw size={16} />{t.retryDelete}</button>}
        {incomplete && <button className="button quiet" onClick={() => void run('openControlFolder', { folder: review.pendingFolder || 'PendingRemoval' })}>{t.openPending}</button>}
      </div>
    </div>
  </div>
}

function ResidualScanSummary({ residual, lang }: { residual: State['appsPage']['residual']; lang: LanguagePack }) {
  return <details className="residual-scan-summary">
    <summary><ShieldCheck size={16} /><strong>{residual.foundSelectable ? lang.residualScanDetails : lang.residualNothingToDelete}</strong><ChevronDown size={14} /></summary>
    <div className="residual-scan-summary-content">
      <p>{lang.residualLocations} <bdi dir="ltr">{residual.scannedLocations}</bdi></p>
      {residual.summary.map(group => <section key={group.id}>
        <strong><bdi dir="auto">{group.name}</bdi></strong>
        <p>{group.status}</p>
        {group.folder && <p>{group.folder}</p>}
        {group.folder && group.location && <div><bdi dir="ltr">{group.location}</bdi></div>}
        {(group.informational?.length ?? 0) > 0 && <ul aria-label={lang.residualReviewOnly}>{group.informational?.map((path: string) =>
          <li key={path}><bdi dir="ltr">{path}</bdi> · {lang.residualReviewOnly}</li>)}</ul>}
      </section>)}
    </div>
  </details>
}

function HistoryScanDialog({ residual, lang, run }: { residual: State['appsPage']['residual']; lang: LanguagePack; run: HostAction }) {
  const [ref, onKeyDown] = useFocusTrap<HTMLDivElement>(true)
  return <div className="modal-backdrop"><div ref={ref} onKeyDown={onKeyDown} tabIndex={-1} className="modal settings-modal"
    role="dialog" aria-modal="true" aria-label={lang.rescanHistory}>
    <h2>{lang.rescanHistory}</h2><p role="status">{residual.stage}</p>
    <button className="button quiet" disabled={residual.historyScanStopping}
      onClick={() => void run('cancelHistoryScan', { scanId: residual.historyScanId })}>{lang.cancel}</button>
  </div></div>
}

function ResidualDisclosure({ className, summary, children }: { className: string; summary: ReactNode; children: () => ReactNode }) {
  const [open, setOpen] = useState(true)
  return <details className={className} open={open} onToggle={e => {
    if (e.target === e.currentTarget) setOpen(e.currentTarget.open)
  }}><summary>{summary}</summary>{open && children()}</details>
}

function ResidualPage<T>({ rows, render, ar }: { rows: T[]; render: (item: T) => ReactNode; ar: boolean }) {
  const [page, setPage] = useState(0)
  const pages = Math.ceil(rows.length / 50)
  const current = Math.min(page, pages - 1)
  return <>{rows.slice(current * 50, (current + 1) * 50).map(render)}{pages > 1 &&
    <nav aria-label={ar ? 'صفحات المخلفات' : 'Residual pages'}>
      <button className="button quiet" disabled={current === 0} onClick={() => setPage(current - 1)}>{ar ? 'السابق' : 'Previous'}</button>
      <bdi>{current + 1} / {pages}</bdi>
      <button className="button quiet" disabled={current + 1 === pages} onClick={() => setPage(current + 1)}>{ar ? 'التالي' : 'Next'}</button>
    </nav>}</>
}

function ResidualDialog({ residual, lang, run }: { residual: State['appsPage']['residual']; lang: LanguagePack; run: HostAction }) {
  const [pending, setPending] = useState(false)
  const [deleteRequested, setDeleteRequested] = useState(false)
  const [stopPending, setStopPending] = useState(false)
  const deleteObserved = useRef(false)
  const [copiedPath, setCopiedPath] = useState<number | null>(null)
  const [dialogRef, onDialogKeyDown] = useFocusTrap<HTMLDivElement>(true)
  useEffect(() => {
    if (residual.cleaning) deleteObserved.current = true
    else if (deleteObserved.current) { deleteObserved.current = false; setDeleteRequested(false) }
  }, [residual.cleaning])
  const cleaning = Boolean(residual.cleaning || deleteRequested)
  const busy = pending || cleaning
  const ar = lang === words.ar
  const items = residual.items || []
  const eligible = items.filter(item => item.canClean)
  const selected = eligible.filter(item => item.selected).length
  const reviewId = residual.reviewId
  const act = async (action: HostOperation, payload = {}) => {
    setPending(true)
    try { return await run(action, { reviewId, ...payload }) }
    finally { setPending(false) }
  }
  const copyPath = async (index: number, path: string) => {
    let copied = false
    if (navigator.clipboard?.writeText) {
      try { await navigator.clipboard.writeText(path); copied = true } catch { /* fall back to the document copy command */ }
    }
    if (!copied) {
      try {
        const field = document.createElement('textarea')
        field.value = path; field.style.position = 'fixed'; field.style.opacity = '0'
        document.body.appendChild(field); field.select()
        try { copied = document.execCommand('copy') } finally { field.remove() }
      } catch { copied = false }
    }
    setCopiedPath(copied ? index : null)
  }
  const deleteSelected = async () => {
    if (!selected || busy) return
    setDeleteRequested(true)
    try { await run('deleteReviewedResiduals', { reviewId, selectionVersion: residual.selectionVersion ?? 0, confirmed: true }) }
    finally { setDeleteRequested(false) }
  }
  const cancel = async () => {
    if (!cleaning) { await act('skipResiduals'); return }
    if (!residual.cleaning || residual.deleteStopRequested || stopPending) return
    setStopPending(true)
    try { await run('stopResidualCleanup', { reviewId }) }
    finally { setStopPending(false) }
  }
  const toggleSelection = (candidates: ResidualItem[], label: string, update: (selected: boolean) => void) => {
    candidates = candidates.filter(item => item.canClean && item.canSelectInBulk !== false)
    if (candidates.length < 2) return <span className="residual-check-spacer" aria-hidden="true" />
    const count = candidates.filter(item => item.selected).length
    return <input type="checkbox" aria-label={label} checked={count === candidates.length}
      ref={input => { if (input) input.indeterminate = count > 0 && count < candidates.length }}
      disabled={busy} onClick={event => event.stopPropagation()}
      onChange={event => update(event.target.checked)} />
  }
  const isSystemItem = (item: typeof items[number]) =>
    !['File', 'Directory'].includes(item.kind || 'File')
  const reviewReason = (reason?: string) => {
    if (!reason || lang === words.en) return reason
    if (reason.startsWith('Application data associated with')) return 'هذه بيانات إعدادات أو مستخدم مرتبطة بالتطبيق المحذوف. راجع كل ملف وحدده يدويًا. سيُنقل إلى العزل قبل حذفه.'
    if (reason.startsWith('The pre-uninstall updater')) return 'حدّدت إعدادات التحديث قبل الإزالة اسم مجلد الذاكرة المؤقتة هذا.'
    if (reason.startsWith('A binary inside')) return 'يطابق اسم المنتج والناشر في أحد ملفات المجلد بيانات التسجيل السابق.'
    if (reason.startsWith('The shell handler names')) return 'يطابق اسم المعالج المنتج ويشير أمر الفتح إلى ملفه التنفيذي المسجّل.'
    if (reason.startsWith('The shell handler name matches')) return 'يطابق اسم المعالج المنتج، ولم يؤكد أمر الفتح الملكية.'
    if (reason.startsWith('Both registered executable')) return 'يشير مسارا الأيقونة والمزيل المسجّلان إلى مجلد البرنامج نفسه.'
    if (reason.startsWith('Windows Explorer usage')) return 'سجل استخدام محمي في مستكشف Windows يذكر اسم المنتج.'
    if (reason.startsWith('A shared extension')) return 'يشير امتداد ملفات مشترك إلى معالج التطبيق.'
    if (reason.startsWith('The installation log links')) return 'يربط سجل التثبيت هذا العنصر المطابق بالتثبيت السابق. للمراجعة فقط.'
    if (reason.startsWith('The installer process tree touched')) return 'رُصد حدث من عمليات المثبّت لهذا العنصر وطابقته اللقطة النهائية. الملكية غير مؤكدة. للمراجعة فقط.'
    if (reason.startsWith('Exact package-family')) return 'تطابق معرّف الحزمة؛ قد يحتوي بيانات شخصية ويحتاج مراجعة.'
    if (reason.startsWith('Service image') || reason.startsWith('Shortcut target')) return 'يشير إلى مسار التثبيت السابق؛ يجب التحقق من الملكية قبل أي إجراء.'
    if (reason.startsWith('Recorded uninstall identity')) return 'بقيت هوية التثبيت في سجل Windows؛ يلزم التحقق من حالتها.'
    if (reason.startsWith('Scheduled-task name') || reason.startsWith('Shortcut name') || reason.includes('Name match') || reason.includes('name path match') || reason.includes('path match'))
      return 'مطابقة اسم فقط؛ ملكية العنصر غير مؤكدة.'
    return reason
  }
  const renderItem = (item: typeof items[number]) => {
    const system = isSystemItem(item)
    const copyablePath = item.path.replace(/ \[(?:32|64)-bit\]$/, '')
    const name = system ? item.title || item.path : item.path.split(/[\\\\/]/).filter(Boolean).at(-1) || item.path
    return <div className="ud-item" key={item.index}>
      {item.canClean ? <input type="checkbox" checked={item.selected} disabled={busy || !item.itemId} aria-label={item.path}
        onChange={e => void act('selectResidual', { itemId: item.itemId, selected: e.target.checked })} /> : <ShieldCheck size={16} aria-label={lang.residualReviewOnly}/>}
      <details><summary><bdi>{name}</bdi><small>{item.evidence || (item.canClean ? '' : lang.residualReviewOnly)}</small></summary>
        <div className="ud-notes"><bdi dir="ltr">{item.path}</bdi>
          {item.containedFiles != null && <small>{item.countIncomplete ? '≥ ' : ''}{item.containedFiles} {ar ? 'ملفات' : 'files'} · {item.containedFolders} {ar ? 'مجلدات فرعية' : 'subfolders'}</small>}
          {item.reason && <p dir="auto">{reviewReason(item.reason)}</p>}
          <button type="button" className="button quiet" onClick={() => void copyPath(item.index, copyablePath)}>{copiedPath === item.index ? lang.residualCopied : lang.residualCopyPath}</button></div>
      </details></div>
  }
  return (
    <div className="modal-backdrop top-layer" dir={lang === words.ar ? 'rtl' : 'ltr'}>
      <div ref={dialogRef} onKeyDown={onDialogKeyDown} tabIndex={-1} className="ud-dialog" data-flow="residual" role="dialog" aria-modal="true" aria-label={lang.residualTitle}>
        <FlowHeader title={lang.residualTitle}/>
        <div className="ud-body">
        <div className="ud-identity">{residual.groups?.length === 1 && <AppIcon app={residual.groups[0].app} variant="list"/>}<div><h2><bdi>{residual.groups?.length === 1 ? residual.groups[0].app.name : lang.residualTitle}</bdi></h2></div></div>
        {residual.notice && <p role="status">{residual.notice}</p>}
        {cleaning ? <p role="status">{residual.deleteStopRequested ? (ar ? 'سيتوقف التنظيف بعد العنصر الجاري.' : 'Cleanup will stop after the current item.') : lang.residualDeleteRunning}</p>
        : eligible.length > 0 && <p>{ar ? 'قد تتضمن العناصر إعدادات وبيانات شخصية. حدّد ما تريد تنظيفه.' : 'Items may include personal data and settings. Select what you want to clean.'}</p>}
        <div className="ud-groups" aria-label={lang.residualTitle}>
          {(residual.groups || []).map(group => { const groupItems = items.slice(group.offset, group.offset + group.count)
            const files = groupItems.filter(item => !isSystemItem(item))
            const registry = groupItems.filter(item => item.kind === 'RegistryKey' || item.kind === 'RegistryValue')
            const system = groupItems.filter(item => isSystemItem(item) && item.kind !== 'RegistryKey' && item.kind !== 'RegistryValue')
            const selectGroup = (selected: boolean, kind?: string) =>
              void act('selectResidualGroup', { appId: group.app.id, selected, ...(kind ? { kind } : {}) })
            return group.count === 0 ?
            <div key={group.app.id} className="residual-group residual-group-empty-row" title={group.reason || group.status}>
              <AppIcon app={group.app} variant="small" fallbackLabel={lang.iconUnavailable} />
              <strong><bdi dir="auto">{group.app.name}</bdi></strong>
              <span className="residual-group-scan-status" title={[group.reason, ...(group.coverageIssues || [])].filter(Boolean).join('\n') || group.status}>{group.status}{group.reason && <> — {group.reason}</>}{group.coverageIssues?.length ? <> — {lang.residualUnavailableScope}: {group.coverageIssues[0]}</> : null}</span>
              <span>{lang.residualFound} <bdi dir="ltr">0</bdi></span>
            </div> : <ResidualDisclosure key={group.app.id} className="residual-group" summary={<><span className="tree-expander" aria-hidden="true" />
              {toggleSelection(groupItems.filter(item => item.canClean), group.app.name, selectGroup)}
              <AppIcon app={group.app} variant="small" fallbackLabel={lang.iconUnavailable} />
              <strong><bdi dir="auto">{group.app.name}</bdi></strong>
              <span><bdi dir="ltr">({group.count})</bdi></span>
            </>}>{() => <div className="residual-group-items">
              {group.coverageIssues?.length ? <small title={group.coverageIssues.join('\n')}>{lang.residualUnavailableScope}: {group.coverageIssues.join('; ')}</small> : null}
              {([
                { kind: 'registry', label: lang.residualRegistry, rows: registry, icon: <LayoutGrid size={14} /> },
                { kind: 'files', label: lang.residualFilesSection, rows: files, icon: <FolderOpen size={14} /> },
                { kind: 'system', label: ar ? 'مكونات النظام' : 'System components', rows: system, icon: <Settings size={14} /> },
              ]).filter(category => category.rows.length > 0).map(category =>
                <ResidualDisclosure className="residual-kind-group" key={category.kind} summary={<><span className="tree-expander" aria-hidden="true" />
                    {toggleSelection(category.rows.filter(item => item.canClean), category.label, checked => selectGroup(checked, category.kind))}
                    {category.icon}{category.label} <bdi dir="ltr">({category.rows.length})</bdi>
                  </>}>{() => <ResidualPage rows={category.rows} render={renderItem} ar={ar}/>}
                </ResidualDisclosure>)}
            </div>}
          </ResidualDisclosure>})}
        </div>
        </div><footer className="ud-residual-footer">
        {cleaning ? <div className="residual-delete-progress">
          <progress aria-label={lang.residualDeleteRunning} value={residual.deleteProcessed || 0} max={Math.max(1, residual.deleteTotal || selected)} />
          <bdi dir="ltr" title={residual.deleteCurrentPath}>{residual.deleteCurrentPath || residual.deleteCurrentApp || '—'}</bdi>
        </div> : eligible.length ? <>
          {eligible.filter(item => item.canSelectInBulk !== false).length > 1 && <label className="residual-select-toggle">
            {toggleSelection(eligible, lang.residualSelectAll, checked => void act(checked ? 'selectAllResiduals' : 'deselectBulkResiduals'))}
            {lang.residualSelectAll}
          </label>}
          <span className="residual-select-toggle" role="status">{lang.residualSelected} <bdi dir="ltr">{selected}/{eligible.length}</bdi></span>
        </> : <p className="residual-select-toggle" role="status">{lang.residualNothingToDelete}</p>}
        <div className="ud-actions">
            <button className="button quiet" disabled={pending || stopPending || (cleaning && (!residual.cleaning || residual.deleteStopRequested))} onClick={() => void cancel()}>{cleaning ? lang.cancel : eligible.length ? (ar ? 'تخطي التنظيف' : 'Skip cleanup') : lang.close}</button>
            <button className="button residual-danger" disabled={selected === 0 || busy} onClick={() => void deleteSelected()}>
              {selected > 0 && eligible.filter(item => item.selected).every(item => item.kind === 'File') ? (ar ? 'نقل إلى الحجر' : 'Quarantine') : (ar ? 'تنظيف المحدد' : 'Clean selected')}
            </button>
        </div>
        </footer>
      </div>
    </div>
  )
}


export default App
// Isolated component tests import these; no test state is included in the product.
export { AppIcon }
