import MarkdownIt from 'markdown-it'
import footnote from 'markdown-it-footnote'
import mark from 'markdown-it-mark'
import texmath from 'markdown-it-texmath'
import katex from 'katex'
import 'katex/dist/katex.min.css'
import hljs from 'highlight.js/lib/common'
import DOMPurify from 'dompurify'
import Turndown from 'turndown'
import { gfm } from 'turndown-plugin-gfm'
import { imageOrigin, imageURL, imageWidth, isEmbedded } from './table-images.js'

const math = { renderToString: (value, options) =>
  katex.renderToString(value, { ...options, throwOnError: false, trust: false, maxSize: 50, maxExpand: 500 }) }
export const md = new MarkdownIt({
  html: false, breaks: true, linkify: true,
  highlight(code, language) {
    if (language === 'mermaid') return `<pre class="diagram">${md.utils.escapeHtml(code)}</pre>`
    if (language && hljs.getLanguage(language)) return hljs.highlight(code, { language }).value
    return ''
  }
}).use(mark).use(footnote).use(texmath, { engine: math, delimiters: 'dollars' })

const defaultImage = md.renderer.rules.image
md.renderer.rules.image = (tokens, index, ...args) => {
  const token = tokens[index]
  const src = token.attrGet('src')
  const ref = /^nbimg:([a-f0-9]{32})$/.exec(src)
  if (ref) {
    const url = imageURL(ref[1])
    if (!url) return '[图片]'
    const width = /^width=(\d{1,4})$/.exec(token.attrGet('title'))
    token.attrSet('src', url)
    token.attrSet('data-nb-image', ref[1])
    token.attrSet('width', String(imageWidth(width ? +width[1] : 160)))
    if (url.startsWith(imageOrigin)) token.attrSet('loading', 'lazy')
    token.attrSet('title', '图片')
  } else {
    // A literal URL in imported Markdown must not access private resources.
    try {
      if (new URL(src, document.baseURI).origin === imageOrigin) return '[图片]'
    } catch { return '[图片]' }
  }
  return defaultImage(tokens, index, ...args)
}

// Only the inline tags emitted by the formatting controls are accepted.
export const spanTag = /^<(?:\/?u|\/?sub|\/?sup|\/span|span style="(?:color:#[0-9a-f]{6}|font-size:\d{1,2}px|font-family:[\w\u4e00-\u9fff ]{1,40})")>/i
md.inline.ruler.before('emphasis', 'bookSpan', (state, silent) => {
  if (state.src[state.pos] !== '<') return false
  const tag = spanTag.exec(state.src.slice(state.pos))
  if (!tag) return false
  if (!silent) state.push('html_inline', '', 0).content = tag[0]
  state.pos += tag[0].length
  return true
})
md.core.ruler.after('inline', 'bookBlocks', state => {
  let count = 0
  state.tokens.forEach((token, i, tokens) => {
    if (token.type === 'heading_open') token.attrSet('id', 'section-' + count++)
    if (token.type !== 'inline' || !token.children?.length) return
    const first = token.children[0]
    if (tokens[i - 2]?.type === 'list_item_open' && first.type === 'text' && /^\[[ xX]\] /.test(first.content)) {
      const box = new state.Token('html_inline', '', 0)
      box.content = `<input type="checkbox" data-line="${token.map[0]}" ${first.content[1] === ' ' ? '' : 'checked'}>`
      first.content = first.content.slice(4)
      token.children.unshift(box)
    }
  })
})
export function headings(source) {
  const tokens = md.parse(source, {})
  return tokens.flatMap((t, index) => t.type === 'heading_open'
    ? [{ level: Number(t.tag[1]), line: t.map[0] + 1, title:tokens[index + 1].children
        .filter(child => child.type !== 'html_inline').map(child => child.content).join('') }] : [])
}
export function render(source) {
  const env = {}
  const tokens = md.parse(source, env)
  // Markdown normally discards blank rows. Preserve their space on ruled paper,
  // especially above the first paragraph and alongside handwritten annotations.
  const layout = []
  let line = 0
  for (const token of tokens) {
    if (token.level === 0 && token.map && token.block) {
      const gap = token.map[0]-line
      if (gap > 0) layout.push({ type:'html_block', block:true,
        content:`<div style="height:calc(var(--row) * ${gap})"></div>` })
      line = Math.max(line, token.map[1])
    }
    layout.push(token)
  }
  let html = md.renderer.render(layout,md.options,env)
  if (/^\[toc\]\s*$/im.test(source)) {
    const toc = headings(source).map((h, i) =>
      `<a href="#section-${i}" style="padding-left:${(h.level - 1) * 16}px">${md.utils.escapeHtml(h.title)}</a>`).join('')
    html = html.replace(/<p>\[toc\]<\/p>/gi, `<div class="toc">${toc}</div>`)
  }
  return DOMPurify.sanitize(html, { ADD_TAGS: ['eq', 'eqn', 'section'], FORBID_TAGS: ['style', 'form'] })
}

const converter = new Turndown({ headingStyle: 'atx', codeBlockStyle: 'fenced', bulletListMarker: '-' })
converter.use(gfm)
converter.keep(['u', 'sub', 'sup'])
export function fromHTML(html) {
  const clean = DOMPurify.sanitize(html, { FORBID_TAGS: ['style', 'form', 'iframe', 'object', 'svg'] })
  const body = new DOMParser().parseFromString(clean, 'text/html').body
  const original = body.querySelector('template#noteboard-source')
  if (original) {
    const saved = body.querySelector('template#noteboard-layer')
    const layer = saved ? JSON.parse(saved.content.textContent) : null
    if (layer?.objects?.some(item => (item.type === 'Image' && !isEmbedded(item.content)) ||
        (item.type !== 'Text' && typeof item.content === 'string' && item.content.startsWith('nbasset:'))))
      throw Error('请导入包含完整图片数据的 HTML 文件。')
    const tableImages = {}
    for (const img of body.querySelectorAll('img[data-nb-image]')) {
      const src = img.getAttribute('src') || ''
      if (!/^[a-f0-9]{32}$/.test(img.dataset.nbImage)) continue
      if (!/^data:image\/(?:png|jpeg);base64,/.test(src)) throw Error('HTML 中的表格图片没有嵌入文件。')
      tableImages[img.dataset.nbImage] = src.slice(src.indexOf(',') + 1)
    }
    return {text:original.content.textContent,layer,tableImages}
  }
  return {text:converter.turndown(body)}
}

let sequence = 0, renderer
export async function diagrams(node) {
  const blocks = [...node.querySelectorAll('pre.diagram')]
  if (!blocks.length) return
  renderer ??= import('mermaid').then(({ default: api }) => {
    api.initialize({ startOnLoad: false, securityLevel: 'strict', htmlLabels: false,
      maxTextSize: 50000, suppressErrorRendering: true })
    return api
  })
  const api = await renderer
  for (const block of blocks) {
    try {
      const { svg } = await api.render('diagram' + ++sequence, block.textContent)
      block.innerHTML = DOMPurify.sanitize(svg, { USE_PROFILES: { svg: true, svgFilters: true } })
    } catch { block.className = 'diagram-error' }
  }
}
