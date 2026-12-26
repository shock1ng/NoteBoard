import { undo, redo } from '@codemirror/commands'
import { openSearchPanel, findNext, findPrevious, setSearchQuery, SearchQuery, gotoLine } from '@codemirror/search'
import { live, editableBounds, editMode } from './live.js'

const styles = { font:'font-family', size:'font-size', color:'color' }
const headingPrefix = /^#{1,6}(?:[ \t]+|$)/
export const onHeading = state => state.field(editMode) === 'live' &&
  headingPrefix.test(state.doc.lineAt(state.selection.main.head).text)

function styleSelection(view, property, value) {
  const {state} = view, {doc} = state
  const sel = state.selection.main
  const {hidden, pairs} = state.field(live)
  const start = doc.lineAt(sel.from), end = doc.lineAt(sel.to)
  const wholeHeading = sel.empty && onHeading(state)
  const open = `<span style="${property}:${value}">`
  const edits = []
  let anchor, head, delta = 0
  for (let n = start.number; n <= end.number; n++) {
    const line = doc.line(n)
    const left = wholeHeading ? line.from : Math.max(line.from, sel.from)
    const right = wholeHeading ? line.to : Math.min(line.to, sel.to)
    const {from, to} = editableBounds(state, left, right)
    if (from === to && (!sel.empty || wholeHeading)) continue
    // Split at formatting boundaries so overlapping selections never put a
    // closing span in the wrong paragraph or on the wrong side of another tag.
    const tokens = []
    hidden.between(from, to, (a,b) => { if (a < to && b > from) tokens.push({a,b}) })
    tokens.sort((a,b) => a.a - b.a)
    let pos = from
    for (const {a,b} of [...tokens, {a:to,b:to}]) {
      if (pos < a || from === to) {
        const current = pairs.find(({open:old, close}) => old.style?.startsWith(property + ':') &&
          old.to <= pos && close.from >= a &&
          editableBounds(state, old.to, close.from).from === pos &&
          editableBounds(state, old.to, close.from).to === a)
        if (current) {
          const old = current.open
          edits.push({from:old.from, to:old.to, insert:open})
          delta += open.length - (old.to - old.from)
          anchor ??= pos + delta
          head = a + delta
        } else {
          const text = state.sliceDoc(pos,a)
          edits.push({from:pos, to:a, insert:open + text + '</span>'})
          anchor ??= pos + delta + open.length
          head = a + delta + open.length
          delta += open.length + 7
        }
      }
      pos = b
    }
  }
  if (!edits.length) return
  view.dispatch({changes:edits, selection:{anchor,head}, scrollIntoView:true})
  view.focus()
}

export function run(view, action, value) {
  const { state } = view
  const sel = state.selection.main
  const { from, to } = editableBounds(state, sel.from, sel.to)
  const text = state.sliceDoc(from, to)
  const start = state.doc.lineAt(from)
  const end = state.doc.lineAt(to)
  function change(left, right, insert, anchor = left + insert.length, head = anchor) {
    view.dispatch({ changes: { from: left, to: right, insert }, selection: { anchor, head }, scrollIntoView: true })
    view.focus()
  }
  function surround(a, b = a, fallback = '') {
    if (from >= a.length && state.sliceDoc(from - a.length, from) === a && state.sliceDoc(to, to + b.length) === b)
      return change(from - a.length, to + b.length, text, from - a.length, to - a.length)
    const middle = text || fallback
    change(from, to, a + middle + b, from + a.length, from + a.length + middle.length)
  }
  const markers = { bold:'**', italic:'*', strike:'~~', code:'`', mark:'==', math:'$' }
  if (action in markers) return surround(markers[action], undefined, action === 'math' ? 'x^2' : '')
  if (action in styles && state.field(editMode) === 'live')
    return styleSelection(view, styles[action], value + (action === 'size' ? 'px' : ''))
  if (action in styles)
    return surround(`<span style="${styles[action]}:${value}${action === 'size' ? 'px' : ''}">`, '</span>')
  if (action === 'heading') {
    const prefix = value ? value+' ' : ''
    const edits = []
    for (let n = start.number; n <= end.number; n++) {
      const line = state.doc.line(n)
      const old = headingPrefix.exec(line.text)?.[0] ?? ''
      if (old !== prefix) edits.push({from:line.from, to:line.from+old.length, insert:prefix})
    }
    const changes = state.changes(edits)
    const pos = changes.mapPos(to, 1)
    view.dispatch({changes, selection:{anchor:pos}, scrollIntoView:true})
    view.focus()
    return
  }
  const prefixes = { number:'1. ', task:'- [ ] ', bullet:'- ', quote:'> ' }
  if (action in prefixes) {
    const lines = state.sliceDoc(start.from, end.to).split('\n')
    const prefix = prefixes[action]
    const clear = lines.every(l => action === 'number' ? /^\d+\. /.test(l) :
      action === 'task' ? /^- \[[ xX]\] /.test(l) : l.startsWith(prefix))
    const result = lines.map((l,i) => {
      if (clear) return action === 'number' ? l.replace(/^\d+\. /,'') : l.slice(prefix.length)
      return (action === 'number' ? `${i+1}. ` : prefix) + l.replace(/^(?:(?:[-*+]|\d+\.) (?:\[[ xX]\] )?|> )/, '')
    }).join('\n')
    return change(start.from, end.to, result)
  }
  switch (action) {
    case 'undo': return undo(view)
    case 'redo': return redo(view)
    case 'underline': return surround('<u>', '</u>')
    case 'sub': return surround('<sub>', '</sub>')
    case 'sup': return surround('<sup>', '</sup>')
    case 'goto': return gotoLine(view)
    case 'date': return change(from,to,new Date().toLocaleString('zh-CN',{ dateStyle:'short', timeStyle:'short' }))
    case 'link': return surround('[', '](https://)', '链接文字')
    case 'image': return surround('![', '](https://)', '图片说明')
    case 'replace':
    case 'find':
      if (value) {
        view.dispatch({ effects: setSearchQuery.of(new SearchQuery({ search: value, literal: true })), selection: { anchor: 0 } })
        findNext(view)
      }
      openSearchPanel(view)
      if (action === 'replace') view.dom.querySelector('input[name=replace]')?.focus()
      return
    case 'next': return findNext(view)
    case 'previous': return findPrevious(view)
    case 'footnote': {
      const used = new Set()
      for (const match of state.doc.toString().matchAll(/\[\^(\d+)\]/g)) used.add(Number(match[1]))
      let next = 1
      while (used.has(next)) next++
      const id = `[^${next}]`
      const suffix = `\n\n${id}: 脚注内容`
      const head = state.doc.length + id.length + suffix.length
      view.dispatch({ changes: [{from:to, insert:id},{from:state.doc.length,insert:suffix}],
        selection:{ anchor:head-4, head }, scrollIntoView:true })
      view.focus()
      return
    }
  }
  const block = {
    fence:'```js\n' + (text || 'const value = 1;') + '\n```',
    table:'| 列一 | 列二 |\n| --- | --- |\n| 内容 | 内容 |',
    equation:'$$\n' + (text || '\\int_a^b f(x)\\,dx') + '\n$$',
    diagram:'```mermaid\nflowchart LR\n  A[开始] --> B[结束]\n```',
    toc:'[TOC]', rule:'---'
  }[action]
  if (block) change(from, to, (from > 0 ? '\n\n' : '') + block + '\n\n')
}
