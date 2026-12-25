import { build } from 'esbuild'
import { mkdir, readFile, writeFile, copyFile, readdir, unlink } from 'node:fs/promises'
import { fileURLToPath } from 'node:url'
import path from 'node:path'

process.chdir(fileURLToPath(new URL('.', import.meta.url)))
const outdir = '../../Assets/Notebook'
await mkdir(outdir, { recursive: true })
const bundle = await build({
  absWorkingDir: process.cwd(),
  entryPoints: ['book.js'], bundle: true, minify: true, target: 'chrome109',
  outdir, format: 'esm', splitting: true, chunkNames: 'lib/nb[hash]',
  loader: { '.woff2': 'dataurl' },
  // WebView2 supports WOFF2. Inline just that format so HTML works offline.
  plugins: [{ name:'embedded-fonts', setup(builder) {
    builder.onLoad({ filter:/katex\.min\.css$/ }, async ({ path }) => ({
      loader:'css', contents:(await readFile(path, 'utf8')).replace(/,url\([^)]*\.(?:woff|ttf)\) format\("[^"]+"\)/g, '')
    }))
  } }],
  legalComments: 'linked', metafile: true
})
const outputs = new Set(Object.keys(bundle.metafile.outputs).map(file => path.resolve(file)))
for (const name of await readdir(`${outdir}/lib`)) {
  const file = path.resolve(outdir, 'lib', name)
  if (/^[\w.-]+\.js(\.LEGAL\.txt)?$/.test(name) && !outputs.has(file.replace(/\.LEGAL\.txt$/, '')))
    await unlink(file)
}
await copyFile('index.html', path.join(outdir, 'index.html'))
const licenses = new Set()
for (const file of Object.keys(bundle.metafile.inputs)) {
  const segments = file.split('node_modules/')
  if (segments.length === 1) continue
  const name = segments.pop().match(/^(@[^/]+\/)?[^/]+/)[0]
  licenses.add(segments.join('node_modules/') + 'node_modules/' + name)
}
const notices = []
for (const root of [...licenses].sort()) {
  const pkg = JSON.parse(await readFile(`${root}/package.json`))
  const files = (await readdir(root)).filter(n => /^(licen[cs]e|copying|notice)\b/i.test(n))
  notices.push(`${pkg.name} ${pkg.version} · ${pkg.license || ''}`)
  for (const file of files) notices.push(await readFile(`${root}/${file}`, 'utf8'))
}
await writeFile(`${outdir}/ThirdPartyNotices.txt`, notices.join('\n\n'))
