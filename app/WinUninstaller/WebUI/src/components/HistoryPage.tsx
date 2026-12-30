import { useState } from 'react'
import { History, RotateCcw, Search, Trash2 } from 'lucide-react'
import { useFocusTrap } from '../hooks/use-focus-trap'
import { historyTimestamp, historyOutcome } from '../presentation'
import { words } from '../ui-strings'
import type { HostAction } from '../host-operations'
import type { HistoryItem, State } from '../host-contract'
import { AppIcon } from './AppIcon'
import { ModalHeader } from './ModalHeader'
import { VirtualList } from './VirtualList'

type LanguagePack = typeof words.en

export default function HistoryPage({ page, lang, run, onClear }: { page: State['historyPage']; lang: LanguagePack; run: HostAction; onClear: () => void }) {
  const labels = page.labels || {}
  const [query, setQuery] = useState(page.search || '')
  const [changingPage, setChangingPage] = useState(false)
  const [detailsRef, onDetailsKeyDown] = useFocusTrap<HTMLDivElement>(Boolean(page.details))
  const changePage = async (direction: 'newer' | 'older') => {
    setChangingPage(true)
    try { await run('changeHistoryPage', { direction, page: page.pageNumber }) }
    finally { setChangingPage(false) }
  }
  return (
    <div className="history-page">
      <header className="page-header">
        <div>
          <h1>{lang.uninstallHistory}</h1>
          <p className="subtitle">{lang.historyDescription}</p>
        </div>
        <div className="header-actions">
          <label><input type="checkbox" checked={Boolean(page.showTestRecords)}
            onChange={e => void run('setShowTestRecords', { value: e.target.checked })}/>{labels.showTestRecordsLabel || (lang === words.ar ? 'عرض سجلات الاختبار' : 'Show test records')}</label>
          <form className="searchbox" onSubmit={event => { event.preventDefault(); void run('searchHistory', { value: query }) }}>
            <input type="search" maxLength={256} aria-label={lang.search} placeholder={lang.search} value={query} onChange={e => {
              setQuery(e.target.value)
              if (!e.target.value) void run('searchHistory', { value: '' })
            }}/>
            <button className="icon-button" aria-label={lang.search}><Search size={15}/></button>
          </form>
          <button className="button quiet" disabled={Boolean(page.notice) || !page.records?.length || query !== (page.search || '')}
            aria-label={lang.exportApps} onClick={() => void run('exportHistory')}>CSV</button>
          <button className="button quiet" onClick={() => void run('loadHistory')}><RotateCcw size={15} />{lang.refresh}</button>
          <button className="button quiet" disabled={Boolean(page.notice) || !page.records?.length || Boolean(page.search || query)} onClick={onClear}><Trash2 size={15} />{lang.clearHistory}</button>
        </div>
      </header>
      <section className="apps-surface">
        <div className="table-head history-head">
          <div className="head-app-name">{labels.applicationLabel || lang.application}</div>
          <div>{lang.engine}</div>
          <div>{lang.status}</div>
          <div>{lang.residuals}</div>
          <div>{lang.date}</div>
        </div>
        {page.notice ? <p role="status">{page.notice}</p> : (page.records || []).length ? (
          <VirtualList key={page.records[0].id} items={page.records as HistoryItem[]} rowHeight={56} render={(item: HistoryItem) => (
            <div className="app-row history-row" data-outcome={item.outcome}>
              <div className="app-name-cell">
                <AppIcon app={item} variant="small" />
                <div className="app-name-meta">
                  <button className="button quiet" title={lang.details} aria-label={lang.details + ' · ' + item.name}
                    onClick={() => void run('openHistoryDetails', { id: item.id })}><bdi dir="auto">{item.name}</bdi></button>
                  {item.outcome !== 'QueueProtection' && <span className="publisher-chip"><bdi dir="auto">{item.publisher}</bdi> · <bdi dir="ltr">{item.version}</bdi></span>}
                </div>
              </div>
              <div className="cell-dim">{item.outcome === 'QueueProtection' ? page.restorePointLabel : item.installerType}</div>
              {item.outcome === 'QueueProtection' || item.outcome === 'ForcedRegistration' ? <div className="history-residual" title={item.status}>{item.status}</div> : <div className={historyOutcome(item, lang === words.ar ? 'ar' : 'en').tone} title={item.status}>{historyOutcome(item, lang === words.ar ? 'ar' : 'en').label}{historyOutcome(item, lang === words.ar ? 'ar' : 'en').showExit && item.exitCode != null && <bdi dir="ltr"> ({item.exitCode})</bdi>}</div>}
              <div className="history-residual" title={item.residualStatus}>{item.residualStatus}{item.canRescan && <button className="button quiet icon-button" title={lang.rescanHistory} aria-label={`${lang.rescanHistory}: ${item.name}`} onClick={() => void run('openHistoryDetails', { id: item.id })}><RotateCcw size={14}/></button>}</div>
              <div className="history-timestamp" title={item.date}><bdi dir="ltr">{historyTimestamp(item.date).date}</bdi><bdi dir="ltr">{historyTimestamp(item.date).time}</bdi></div>
            </div>
          )} />
        ) : (
          <div className="empty-state">
            <History size={36} className="text-muted" />
            <strong>{page.search ? lang.emptyApps : lang.noHistoryRecords}</strong>
          </div>
        )}
        {!page.notice && page.records?.length > 0 && page.range && (
          <nav className="history-pagination" aria-label={lang.historyPagination}>
            <span aria-live="polite">{lang.historyShowing} <bdi dir="ltr">{page.range}</bdi></span>
            <div className="history-pagination-actions">
              <button className="button quiet" disabled={changingPage || !page.hasNewerPage} onClick={() => void changePage('newer')}>{lang.historyNewerPage}</button>
              <button className="button quiet" disabled={changingPage || !page.hasOlderPage} onClick={() => void changePage('older')}>{lang.historyOlderPage}</button>
            </div>
          </nav>
        )}
      </section>
      {page.details && <div className="modal-backdrop">
        <div ref={detailsRef} onKeyDown={onDetailsKeyDown} tabIndex={-1} className="modal settings-modal" role="dialog" aria-modal="true" aria-label={page.details.name}>
          <ModalHeader closeLabel={lang.close} icon={<History />} title={page.details.name} close={() => void run('closeHistoryDetails')} />
          {page.details.outcome === 'QueueProtection' ? <div className="setting-block protection-details">
            <h3>{page.restorePointLabel}</h3><p>{page.details.status}</p>
            <h3>{page.registryBackupLabel}</h3><p>{page.details.residualStatus}</p>
            <pre className="protection-evidence" dir="auto">{page.details.notes}</pre>
          </div> : <div className="setting-block protection-details">
            <p>{page.details.status} · {page.details.residualStatus}</p>
            {page.details.exitCode != null && <p>{lang.exitCodeLabel} <bdi dir="ltr">{page.details.exitCode}</bdi></p>}
            {page.details.hasAppxLog && <button className="button quiet" onClick={() => void run('openHistoryLog', { id: page.details?.id })}>{lang.openAppxLog}</button>}
            <pre className="protection-evidence" dir="auto">{page.details.notes}</pre>
            {page.details.canRescan ? <div className="modal-actions">
              <button className="button quiet" onClick={() => void run('rescanHistoryResiduals', { id: page.details?.id, deep: false })}>{lang.rescanHistory}</button>
              <button className="button quiet" onClick={() => void run('rescanHistoryResiduals', { id: page.details?.id, deep: true })}>{lang.rescanHistoryDeep}</button>
            </div> : <p>{lang.rescanHistoryUnavailable}</p>}
          </div>}
        </div>
      </div>}
    </div>
  )
}
