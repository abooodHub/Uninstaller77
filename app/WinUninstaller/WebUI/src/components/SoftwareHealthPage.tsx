import './activity-log.css'
import './SoftwareHealthPage.css'
import { FolderOpen, RefreshCw, Square } from 'lucide-react'
import type { State } from '../host-contract'
import type { HostAction } from '../host-operations'
import { softwareHealthWords } from '../software-health-strings'

export default function SoftwareHealthPage({ page, language, run }: { page: State['healthPage']; language: State['language']; run: HostAction }) {
  const lang = softwareHealthWords[language]
  const running = page?.state === 'Running'
  const results = new Map(page?.results.map(result => [result.key, result]))
  const number = new Intl.NumberFormat(language)
  const status = running ? (page.cancelRequested ? lang.cancelling : lang.running)
    : page?.state === 'Cancelled' ? lang.cancelled
    : page?.state === 'Failed' ? lang.failed
    : page?.state === 'Done' ? lang.finished : ''
  const links = {
    leftovers: [lang.history, 'History'], hibernation: [lang.startup, 'StartupApps'], malicious: [lang.extensions, 'BrowserExtensions'],
  }
  return <>
    <header className="page-header workspace-page-header"><h1>{lang.title}</h1></header>
    <section className="apps-surface health-surface" aria-label={lang.title}>
      <div className="toolbar catalog-toolbar health-toolbar">
        {running ? <button className="button quiet" disabled={page.cancelRequested} onClick={() => void run('cancelSoftwareHealth')}>
          <Square size={14}/>{lang.cancel}
        </button> : <button className="button primary" onClick={() => void run('scanSoftwareHealth')}><RefreshCw size={15}/>{lang.scan}</button>}
        <button className="button quiet" disabled={running} onClick={() => void run('chooseSoftwareHealthFolder')}><FolderOpen size={15}/>{lang.folder}</button>
        <span role="status">{status}{running && <> <bdi>{number.format(results.size)}/{number.format(9)}</bdi></>}</span>
      </div>
      <div className="health-checks">
        {Object.entries(lang.sections).map(([key, [title, description]]) => {
          const result = results.get(key)
          const state = result?.state ?? (running ? 'Pending' : page?.state === 'Cancelled' || page?.state === 'Failed' ? 'Cancelled' : 'Idle')
          const link = links[key as keyof typeof links]
          const count = result?.count ?? 0
          const management = lang.manage[key as keyof typeof lang.manage]
          return <details className="installation-log health-check" key={key} data-health-section={key} data-health-state={state}>
            <summary>
              <strong>{title}</strong>
              <span>{lang.states[state as keyof typeof lang.states] ?? state}
                {count > 0 && <> · <bdi>{number.format(count)}</bdi> {lang.findings}</>}
              </span>
            </summary>
            <div className="installation-log-body">
              <p>{description}</p>
              {key === 'packages' && page?.folder && <p><bdi dir="ltr">{page.folder}</bdi></p>}
              {result && <>
                <p>{lang.checked} <bdi>{number.format(result.checked)}</bdi>
                  {result.count > result.findings.length && <> · {lang.shown} <bdi>{number.format(result.findings.length)}/{number.format(result.count)}</bdi></>}
                </p>
                {result.findings.length > 0 && <ul>{result.findings.map((finding, index) => <li key={index}>
                  <bdi>{finding.name}</bdi> · {lang.reasons[finding.reason as keyof typeof lang.reasons] ?? finding.reason}
                  <small><bdi dir="ltr">{finding.evidence}</bdi></small>
                  {key === 'permissions' && ['webcam', 'microphone', 'location'].includes(finding.reason) && <button className="button quiet" disabled={running} onClick={() => void run('openWindowsAppsSettings', { section: finding.reason })}>{language === 'ar' ? 'إدارة الإذن في ويندوز' : 'Manage permission in Windows'}</button>}
                  {finding.appId && <button className="button quiet" disabled={running} onClick={() => void run('reviewBrokenRegistration', { appId: finding.appId })}>
                    {language === 'ar' ? 'مراجعة الإزالة الإجبارية' : 'Review forced removal'}</button>}
                </li>)}</ul>}
              </>}
              {link && <button className="button quiet" onClick={() => void run('navigate', { target: link[1] })}>{link[0]}</button>}
              {management && count > 0 && <button className="button quiet" disabled={running} onClick={() => void run('openWindowsAppsSettings', { section: key })}>{management}</button>}
            </div>
          </details>
        })}
      </div>
    </section>
  </>
}
