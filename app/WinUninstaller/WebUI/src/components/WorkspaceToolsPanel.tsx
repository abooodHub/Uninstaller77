import { useState } from 'react'
import type { WorkspaceTools } from '../host-contract'
import type { HostAction } from '../host-operations'
import './workspace-tools.css'

export function WorkspaceToolsPanel({ data, run, ar, ready }: {
  data: WorkspaceTools; run: HostAction; ar: boolean; ready: boolean
}) {
  const t = (en: string, arabic: string) => ar ? arabic : en
  const [name, setName] = useState('')
  const [group, setGroup] = useState('')
  const [packageId, setPackageId] = useState('')
  const [query, setQuery] = useState('')
  const [installConfirm, setInstallConfirm] = useState(false)
  const [replaceBaseline, setReplaceBaseline] = useState(false)
  const selectedGroup = data.groups.find(g => g.name === group)
  const selectedPackage = data.restorePackages.includes(packageId) ? packageId : ''
  const size = (kb: number) => kb >= 1048576 ? (kb / 1048576).toFixed(1) + ' GB'
    : kb >= 1024 ? (kb / 1024).toFixed(1) + ' MB' : kb + ' KB'
  const maxSize = data.sizes[0]?.sizeKb || 1
  const visiblePackages = data.restorePackages.filter(id => id.toLowerCase().includes(query.toLowerCase()))
  return <section className="control-section workspace-tools">
    <h2>{t('Inventory tools', 'أدوات جرد البرامج')}</h2>
    <p>{t('Review changes, organize applications and inspect storage from this page.', 'راجع التغييرات ونظّم البرامج وافحص المساحة من هذه الصفحة.')}</p>
    {data.storageUnavailable && <p role="alert">{t('Saved workspace could not be read. Existing data has been preserved.', 'تعذرت قراءة بيانات الأدوات المحفوظة. تم الحفاظ على الملف الحالي.')}</p>}
    <details>
      <summary>{t('Inventory snapshots', 'لقطات الجرد')}</summary>
      <p>{t('Save the current complete inventory as a baseline, then compare after installing or removing programs.', 'احفظ الجرد المكتمل كمرجع ثم قارنه بعد تثبيت البرامج أو إزالتها.')}</p>
      <p>{data.baseline ? new Date(data.baseline).toLocaleString() : t('No baseline saved.', 'لم تُحفظ لقطة مرجعية.')}</p>
      <div className="workspace-actions">
        <button className="button quiet" disabled={!ready || data.busy || data.storageUnavailable} onClick={() => {
          if (!data.baseline) void run('saveInventoryBaseline')
          else setReplaceBaseline(true)
        }}>{t('Save baseline', 'حفظ المرجع')}</button>
        <button className="button quiet" disabled={!ready || !data.baseline || data.busy} onClick={() => void run('compareInventoryBaseline')}>{t('Compare now', 'مقارنة الآن')}</button>
      </div>
      {replaceBaseline && <div className="workspace-actions"><span>{t('Replace the saved baseline?', 'استبدال المرجع المحفوظ؟')}</span>
        <button className="button primary" onClick={async () => { if (await run('saveInventoryBaseline')) setReplaceBaseline(false) }}>{t('Replace', 'استبدال')}</button>
        <button className="button quiet" onClick={() => setReplaceBaseline(false)}>{t('Cancel', 'إلغاء')}</button></div>}
      {data.differences && <div role="status">
        <p>{t('Changes', 'التغييرات')} · {data.differenceCount ?? data.differences.length}</p>
        <div className="workspace-scroll">{data.differences.map((d, i) => <div className="workspace-line" key={i}>
          <span>{d.kind === 'Added' ? t('Added', 'أُضيف') : d.kind === 'Removed' ? t('Removed', 'أُزيل') : t('Version changed', 'تغير الإصدار')}</span>
          <bdi>{d.name}</bdi><small dir="ltr">{d.before}{d.before && d.after ? ' → ' : ''}{d.after}</small>
        </div>)}</div>
        {(data.differenceCount || 0) > data.differences.length && <p>{t('Showing the first 500 changes.', 'تُعرض أول 500 نتيجة.')}</p>}
      </div>}
    </details>
    <details>
      <summary>{t('Saved application groups', 'مجموعات البرامج المحفوظة')}</summary>
      <p>{t('Select programs in All Programs first. Save the selection here, then apply a group to review its current members.', 'حدد البرامج في قائمة البرامج أولاً ثم احفظ التحديد هنا. تطبيق المجموعة يحدد أعضاءها الموجودين للمراجعة فقط.')}</p>
      <div className="workspace-actions">
        <input maxLength={64} value={name} onChange={e => setName(e.target.value)} placeholder={t('Group name', 'اسم المجموعة')} aria-label={t('Group name', 'اسم المجموعة')}/>
        <button className="button quiet" disabled={!ready || data.storageUnavailable || !data.selected || !name.trim()} onClick={async () => { if (await run('saveAppGroup', { name: name.trim() })) setName('') }}>
          {t('Save selection', 'حفظ التحديد')} ({data.selected})
        </button>
      </div>
      <div className="workspace-actions">
        <select value={selectedGroup?.name || ''} onChange={e => setGroup(e.target.value)} aria-label={t('Saved group', 'المجموعة المحفوظة')}>
          <option value="">{t('Choose a group', 'اختر مجموعة')}</option>
          {data.groups.map(g => <option key={g.name} value={g.name}>{g.name} ({g.count})</option>)}
        </select>
        <button className="button quiet" disabled={!ready || !selectedGroup} onClick={() => void run('applyAppGroup', { name: group })}>{t('Select members', 'تحديد الأعضاء')}</button>
        <button className="button quiet" disabled={!selectedGroup} onClick={async () => { if (await run('deleteAppGroup', { name: group })) setGroup('') }}>{t('Delete group', 'حذف المجموعة')}</button>
      </div>
    </details>
    <details>
      <summary>{t('Storage by application', 'المساحة حسب البرنامج')}</summary>
      <p>{t('Largest 30 entries by reported installation size. Unknown sizes are excluded. Shared files may affect estimates.', 'أكبر 30 برنامجًا حسب حجم التثبيت المسجل. الأحجام المجهولة مستبعدة وقد تؤثر الملفات المشتركة على التقدير.')}</p>
      <div className="workspace-scroll">{data.sizes.map((a, i) => <div className="workspace-size" key={i}>
        <bdi>{a.name}</bdi><progress max={maxSize} value={a.sizeKb} aria-label={a.name}/><small dir="ltr">{size(a.sizeKb)}</small>
      </div>)}</div>
      {!data.knownSizeCount && <p>{t('No reported sizes available.', 'لا توجد أحجام مسجلة.')}</p>}
    </details>
    <details>
      <summary>{t('Find portable programs', 'البحث عن البرامج المحمولة')}</summary>
      <p>{t('Scan a folder you choose, up to two subfolder levels and 200 executable candidates. Some folders may be inaccessible. Review each candidate before removal.', 'افحص مجلدًا تختاره حتى مستويين فرعيين وبحد أقصى 200 ملف مرشح. قد يتعذر الوصول لبعض المجلدات. راجع كل مرشح قبل الإزالة.')}</p>
      <button className="button quiet" disabled={data.busy} onClick={() => void run('scanPortableFolder')}>{t('Choose folder', 'اختر مجلدًا')}</button>
      {data.portableRoot && <p><bdi dir="ltr">{data.portableRoot}</bdi> · {data.portable.length}</p>}
      <div className="workspace-scroll">{data.portable.map(p => <div className="workspace-line" key={p.index}>
        <div><strong><bdi>{p.name}</bdi></strong><small dir="ltr">{p.path}</small></div>
        <button className="button quiet" disabled={data.busy || !ready} onClick={() => void run('reviewPortableCandidate', { index: p.index })}>{t('Review', 'مراجعة')}</button>
      </div>)}</div>
      {data.portableRoot && !data.portable.length && <p>{t('No executable candidates found within the scan limits.', 'لم يُعثر على ملفات مرشحة ضمن حدود الفحص.')}</p>}
    </details>
    <details>
      <summary>{t('WinGet export and restore', 'تصدير واستعادة قائمة WinGet')}</summary>
      <p>{t('Export packages from the WinGet source. Restore installs the current available version of each selected package after confirmation.', 'صدّر الحزم من مصدر WinGet. تثبّت الاستعادة الإصدار المتاح حاليًا لكل حزمة تختارها بعد التأكيد.')}</p>
      <div className="workspace-actions">
        <button className="button quiet" disabled={data.busy || !ready} onClick={() => void run('exportWingetList')}>{t('Export list', 'تصدير القائمة')}</button>
        <button className="button quiet" disabled={data.busy} onClick={async () => { setInstallConfirm(false); setPackageId(''); await run('readWingetList') }}>{t('Open list', 'فتح قائمة')}</button>
      </div>
      {data.restorePackages.length > 0 && <>
        <div className="workspace-actions">
          <input value={query} onChange={e => setQuery(e.target.value)} placeholder={t('Filter package IDs', 'تصفية معرّفات الحزم')}/>
          <select value={selectedPackage} onChange={e => { setPackageId(e.target.value); setInstallConfirm(false) }} aria-label={t('Package', 'الحزمة')}>
            <option value="">{t('Choose a package', 'اختر حزمة')}</option>
            {visiblePackages.map(id => <option key={id} value={id}>{id}</option>)}
          </select>
        </div>
        {installConfirm && selectedPackage
          ? <div className="workspace-actions"><span>{t('Install', 'تثبيت')} <bdi>{selectedPackage}</bdi>?</span>
            <button className="button primary" onClick={async () => { if (await run('installWingetPackage', { id: selectedPackage })) setInstallConfirm(false) }}>{t('Confirm install', 'تأكيد التثبيت')}</button>
            <button className="button quiet" onClick={() => setInstallConfirm(false)}>{t('Cancel', 'إلغاء')}</button></div>
          : <button className="button quiet" disabled={!selectedPackage} onClick={() => setInstallConfirm(true)}>{t('Review installation', 'مراجعة التثبيت')}</button>}
      </>}
    </details>
  </section>
}
