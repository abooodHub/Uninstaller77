import { ExternalLink, RotateCcw, Settings } from 'lucide-react'
import type { State } from '../host-contract'
import type { HostAction } from '../host-operations'
import type { words } from '../ui-strings'
import { useFocusTrap } from '../hooks/use-focus-trap'
import { ModalHeader } from './ModalHeader'

type LanguagePack = typeof words.en

export default function SettingsDialog({ state, lang, run }: { state: State; lang: LanguagePack; run: HostAction }) {
  const [dialogRef, onDialogKeyDown] = useFocusTrap<HTMLDivElement>(true)
  const timeout = state.uninstallTimeout
  return (
    <div className="modal-backdrop">
      <div ref={dialogRef} onKeyDown={onDialogKeyDown} tabIndex={-1} className="modal settings-modal workspace-settings" role="dialog" aria-modal="true" aria-label={lang.settings}>
        <ModalHeader closeLabel={lang.close} icon={<Settings />} title={lang.settings} close={() => void run('closeSettings')} />
        <div className="settings-content">
          <div className="setting-block">
            <h3>{lang.appearance}</h3>
            <div className="language-picker">
              <span>{lang.language}</span>
              <div>
                <button className={state.language === 'en' ? 'active' : ''} aria-pressed={state.language === 'en'} onClick={() => void run('setLanguage', { code: 'en' })}>{lang.english}</button>
                <button className={state.language === 'ar' ? 'active' : ''} aria-pressed={state.language === 'ar'} onClick={() => void run('setLanguage', { code: 'ar' })}>{lang.arabic}</button>
              </div>
            </div>
            <label className="protection-option">
              <input type="checkbox" checked={state.reduceMotion} onChange={event => void run('setReduceMotion', { enabled: event.currentTarget.checked })} />
              {state.language === 'ar' ? 'تقليل الحركة' : 'Reduce motion'}
            </label>
          </div>
          {state.queueProtectionSettings && <div className="setting-block">
            <label className="protection-option">
              <input type="checkbox" checked={state.queueProtectionSettings.enabled} onChange={event => void run('setQueueProtection', { enabled: event.currentTarget.checked })} />
              {state.queueProtectionSettings.label}
            </label>
            <p className="subtitle">{state.queueProtectionSettings.hint}</p>
          </div>}
          <div className="setting-block">
            {timeout && <label className="protection-option">{timeout.label} <input type="number" min={timeout.min} max={timeout.max}
              defaultValue={timeout.seconds} onBlur={({ currentTarget: input }) => {
                if (input.value && input.checkValidity()) void run('setUninstallTimeout', { seconds: input.valueAsNumber })
                else input.value = String(timeout.seconds)
              }} /></label>}
            <button type="button" className="button quiet" onClick={() => void run('exportSupportReport')}>{state.language === 'ar' ? 'تصدير تقرير الدعم' : 'Export support report'}</button>
            <button type="button" className="button quiet" title={lang.pendingDeletionDescription} onClick={() => void run('reviewPendingDeletion')}>{lang.pendingDeletionTitle}</button>
            <button type="button" className="button quiet" onClick={() => void run('restoreQuarantine')}><RotateCcw size={14} />{lang.restoreLeftoverBackup}</button>
          </div>
        </div>
        <div className="modal-actions">
          <button className="button quiet" onClick={() => void run('openProductWebsite')}><ExternalLink size={14} />{lang.productWebsite}</button>
          <button className="button primary" onClick={() => void run('closeSettings')}>{lang.close}</button>
        </div>
      </div>
    </div>
  )
}
