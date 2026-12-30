import { gzipSync } from 'node:zlib'
import { readdirSync, readFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = process.argv[2] ?? fileURLToPath(new URL('../dist/', import.meta.url))
const files = []
const visit = directory => {
  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    const path = join(directory, entry.name)
    if (entry.isDirectory()) visit(path)
    else files.push(path)
  }
}
visit(root)

const rows = files.map(path => {
  const bytes = readFileSync(path)
  return { path: relative(root, path).replaceAll('\\', '/'), bytes: bytes.length, gzip: gzipSync(bytes).length }
})
const settings = rows.filter(row => /^assets\/SettingsDialog-[\w-]+\.js$/.test(row.path))
const history = rows.filter(row => /^assets\/HistoryPage-[\w-]+\.js$/.test(row.path))
// Count shared chunks conservatively unless they belong exclusively to on-demand pages.
const pages = ['StartupPage', 'InstallationPage', 'SoftwareHealthPage']
const pageAssets = rows.filter(row => /^assets\/(StartupPage|InstallationPage|SoftwareHealthPage|activity-log)-[\w-]+\.(js|css)$/.test(row.path))
const deferred = [...settings, ...history, ...pageAssets]
const startup = rows.filter(row => !deferred.includes(row))
const sum = (files, extension, field) => files.filter(row => row.path.endsWith(extension)).reduce((total, row) => total + row[field], 0)
const totals = {
  jsBytes: sum(startup, '.js', 'bytes'), jsGzip: sum(startup, '.js', 'gzip'),
  cssBytes: sum(startup, '.css', 'bytes'), cssGzip: sum(startup, '.css', 'gzip'),
  startupGzip: startup.filter(row => /\.(?:html|js|css)$/.test(row.path)).reduce((total, row) => total + row.gzip, 0),
  historyBytes: sum(history, '.js', 'bytes'), historyGzip: sum(history, '.js', 'gzip'),
  settingsBytes: sum(settings, '.js', 'bytes'), settingsGzip: sum(settings, '.js', 'gzip'),
  pageBytes: sum(pageAssets, '.js', 'bytes'), pageCss: sum(pageAssets, '.css', 'bytes')
}
const limits = { jsBytes: 420 * 1024, jsGzip: 130 * 1024, cssBytes: 120 * 1024, cssGzip: 25 * 1024, startupGzip: 160 * 1024,
  historyBytes: 12 * 1024, historyGzip: 5 * 1024, settingsBytes: 4 * 1024, settingsGzip: 2 * 1024,
  pageBytes: 28 * 1024, pageCss: 8 * 1024 }
const failures = Object.entries(limits).filter(([name, limit]) => totals[name] > limit)
const html = readFileSync(join(root, 'index.html'), 'utf8')
if (pages.some(name => !pageAssets.some(row => row.path.startsWith('assets/' + name + '-') && row.path.endsWith('.js'))) ||
    history.length !== 1 || settings.length !== 1 || deferred.some(row => html.includes(row.path))) {
  console.error('FAIL Secondary pages and Settings must each load on demand.')
  process.exitCode = 1
} else if (failures.length) {
  for (const [name, limit] of failures) console.error(`FAIL ${name}: ${totals[name]} > ${limit}`)
  process.exitCode = 1
} else {
  console.log(`PASS bundle budget: JS ${totals.jsBytes} B (${totals.jsGzip} gzip), CSS ${totals.cssBytes} B (${totals.cssGzip} gzip), startup ${totals.startupGzip} B gzip.`)
}
