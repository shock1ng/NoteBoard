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

// Only the inline tags emitted by the formatting controls are accepted.
const spanTag = /^<(?:\/?u|\/?sub|\/?sup|\/span|span style="(?:color:#[0-9a-f]{6}|font-size:\d{1,2}px|font-family:[\w\u4e00-\u9fff ]{1,40})")>/i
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
    ? [{ level: Number(t.tag[1]), line: t.map[0] + 1, title: tokens[index + 1].content }] : [])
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
    const layer = body.querySelector('template#noteboard-layer')
    return {text:original.content.textContent,layer:layer ? JSON.parse(layer.content.textContent) : null}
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
