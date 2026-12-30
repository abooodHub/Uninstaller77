import { readFile, writeFile, mkdir } from 'node:fs/promises'
import { fileURLToPath } from 'node:url'

const root = new URL('../docs/site/', import.meta.url)
const html = await readFile(new URL('index.html', root), 'utf8')
const script = await readFile(new URL('app.js', root), 'utf8')
const dictionary = JSON.parse(script.match(/^const arabic = (\{[\s\S]*?^\});/m)?.[1] ?? '{}')
const escape = value => value.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;').replaceAll('"', '&quot;')
const base = 'https://abooodhub.github.io/Uninstaller77/'
let arabic = html
  .replace('<html lang="en" dir="ltr">', '<html lang="ar" dir="rtl">')
  .replace(/(<([a-z][\w-]*)\b[^>]*\bdata-i18n="([^"]+)"[^>]*>)([^<]*)(<\/\2>)/gi,
    (all, open, tag, key, content, close) => dictionary[key] ? open + escape(dictionary[key]) + close : all)
  .replace(/<[^>]+\bdata-i18n-alt="([^"]+)"[^>]*>/gi, (tag, key) =>
    dictionary[key] ? tag.replace(/\balt="[^"]*"/, 'alt="' + escape(dictionary[key]) + '"') : tag)
  .replaceAll('./assets/', '../assets/')
  .replaceAll('./styles.css', '../styles.css')
  .replaceAll('./app.js', '../app.js')
  .replace('rel="canonical" href="' + base + '"', 'rel="canonical" href="' + base + 'ar/"')
  .replace('property="og:url" content="' + base + '"', 'property="og:url" content="' + base + 'ar/"')
  .replace('https://abooodhub.github.io/Uninstaller77/assets/release-1-programs-en.webp', 'https://abooodhub.github.io/Uninstaller77/assets/release-1-programs-ar.webp')
  .replace(/<a id="language"[^>]*>العربية<\/a>/, '<a id="language" href="../" lang="en" aria-label="Switch to English">English</a>')
  .replace('content="Uninstaller 77 is a Windows desktop app for reviewing installed software, running sequential uninstall queues and inspecting actual results. English and Arabic interfaces."',
    'content="برنامج Uninstaller 77 لإدارة وإزالة برامج ويندوز، ومراجعة المخلفات وبرامج بدء التشغيل، بواجهة عربية وإنجليزية."')
  .replace(/<title>[^<]*<\/title>/, '<title>Uninstaller 77 — إزالة وإدارة برامج ويندوز</title>')
  .replace(/<meta property="og:title"[^>]*>/, '<meta property="og:title" content="Uninstaller 77 — إدارة برامج ويندوز">')
  .replace(/<meta property="og:description"[^>]*>/, '<meta property="og:description" content="إزالة برامج ويندوز ومراجعة نتائج الإزالة والمخلفات بواجهة عربية وإنجليزية.">')
  .replace('id="hero-screenshot" src="../assets/release-1-programs-en.webp"', 'id="hero-screenshot" src="../assets/release-1-programs-ar.webp"')
  .replace('aria-label="Main navigation"', 'aria-label="التنقل الرئيسي"')
  .replace('aria-label="Uninstaller 77 home"', 'aria-label="الصفحة الرئيسية لـ Uninstaller 77"')

const target = new URL('ar/index.html', root)
if (process.argv.includes('--check')) {
  const current = await readFile(target, 'utf8')
  if (current !== arabic) throw new Error('Arabic website is out of date. Run node tools/Build-SiteArabic.mjs.')
} else {
  await mkdir(new URL('ar/', root), { recursive: true })
  await writeFile(target, arabic, 'utf8')
  console.log('Generated ' + fileURLToPath(target))
}
