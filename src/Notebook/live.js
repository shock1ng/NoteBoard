import { StateField, StateEffect } from '@codemirror/state'
import { Decoration, EditorView, WidgetType } from '@codemirror/view'
import { syntaxTree } from '@codemirror/language'
import { undo, redo } from '@codemirror/commands'
import { render, diagrams } from './markdown.js'

export const refresh = StateEffect.define()
// The table widget under the pointer, so the context menu can offer row/column
// commands for the exact cell that was right-clicked.
export const tableContext = { widget: null, r: 0, c: 0 }
export const editMode = StateField.define({
  create: () => 'live',
  update: (current, tr) => tr.effects.find(e => e.is(refresh))?.value ?? current
})

class Fragment extends WidgetType {
  constructor(raw, block = false, row = 40) {
    super()
    this.raw = raw
    this.block = block
    this.row = row
  }
  eq(other) { return other.raw === this.raw && other.block === this.block && other.row === this.row }
  toDOM(view) {
    const el = document.createElement(this.block ? 'div' : 'span')
    el.className = 'widget prose'
    el.innerHTML = this.block ? render(this.raw) : render(this.raw).replace(/^<p>|<\/p>\n?$/g, '')
    if (this.block) {
      const resize = () => {
        if (!el.isConnected) return
        const row = this.row || 40
        el.style.height = 'auto'
        el.style.height = Math.max(row, Math.ceil(el.offsetHeight / row) * row) + 'px'
        view.requestMeasure()
      }
      requestAnimationFrame(resize)
      diagrams(el).then(resize)
      el.querySelectorAll('img').forEach(img => img.addEventListener('load', resize))
    }
    el.addEventListener('mousedown', event => {
      if (event.target.closest('a')) return
      event.preventDefault()
      const start = view.posAtDOM(el)
      view.dispatch({ selection: { anchor: Math.min(start + 1, view.state.doc.length) }, scrollIntoView: true })
      view.focus()
    })
    return el
  }
}
class Check extends WidgetType {
  constructor(done) { super(); this.done = done }
  eq(other) { return other.done === this.done }
  toDOM(view) {
    const box = document.createElement('input')
    box.type = 'checkbox'
    box.checked = this.done
    box.onchange = () => {
      const pos = view.posAtDOM(box)
      view.dispatch({ changes: { from: pos, to: pos + 3, insert: box.checked ? '[x]' : '[ ]' } })
    }
    return box
  }
}

// Split one markdown table row into trimmed cell sources, honouring escaped
// pipes and inline code spans. The optional outer pipes are dropped first.
function splitRow(line) {
  let s = line.trim()
  if (s.startsWith('|')) s = s.slice(1)
  if (s.endsWith('|') && !s.endsWith('\\|')) s = s.slice(0, -1)
  const cells = []
  let cur = '', tick = 0
  for (let i = 0; i < s.length; i++) {
    const ch = s[i]
    if (ch === '\\' && s[i + 1] === '|') { cur += '\\|'; i++; continue }
    if (ch === '`') { let n = 1; while (s[i + n] === '`') n++; tick = tick === n ? 0 : n; cur += '`'.repeat(n); i += n - 1; continue }
    if (ch === '|' && !tick) { cells.push(cur.trim()); cur = '' }
    else cur += ch
  }
  cells.push(cur.trim())
  return cells
}

// Map every rendered cell back to its exact source range so an edit inside one
// cell rewrites only that cell's markdown, never the whole table.
function tableModel(raw, base) {
  const lines = raw.split('\n')
  if (lines.length < 2 || !/^\s*\|?[\s:|-]+\|?\s*$/.test(lines[1]) || !lines[1].includes('-'))
    return { cells: [], cols: 0, rows: lines.length, rowText: lines }
  const aligns = (lines[1] ? splitRow(lines[1]) : []).map(s => {
    const l = s.startsWith(':'), r = s.endsWith(':')
    return l && r ? 'center' : r ? 'right' : l ? 'left' : ''
  })
  const cells = []
  let cols = 0, lineStart = base
  for (let li = 0; li < lines.length; li++) {
    const text = lines[li]
    if (li === 1) { lineStart += text.length + 1; continue }
    const r = li === 0 ? 0 : li - 1
    const parts = splitRow(text)
    let cursor = 0
    for (let c = 0; c < parts.length; c++) {
      const src = parts[c]
      const rel = src ? text.indexOf(src, cursor) : -1
      const from = lineStart + (rel < 0 ? 0 : rel)
      cells.push({ r, c, head: li === 0, raw: src, align: aligns[c] || '',
        from, to: from + src.length, valid: rel >= 0 })
      if (rel >= 0) cursor = rel + src.length
      cols = Math.max(cols, c + 1)
    }
    lineStart += text.length + 1
  }
  return { cells, cols, rows: lines.length - 1, rowText: lines }
}

function cellHTML(cell) {
  return render(cell.raw).replace(/^<p>|<\/p>\n?$/g, '')
}

// Serialize a contenteditable code block, treating <br> (inserted by Enter) as
// a newline so the source maps back exactly.
function codeText(pre) {
  let out = ''
  for (const node of pre.childNodes) {
    if (node.nodeType === 3) out += node.nodeValue
    else if (node.nodeName === 'BR') out += '\n'
    else out += codeText(node)
  }
  return out
}

// A live table stays a real table even while the caret is inside it. Each cell
// is editable in place; the focused cell shows its own markdown source so the
// user types into the table instead of falling back to the raw pipe syntax.
class LiveTable extends WidgetType {
  constructor(raw, from, row = 40) {
    super()
    this.raw = raw
    this.from = from
    this.row = row
    this.model = tableModel(raw, from)
    this.focused = null
    this.pending = null
    this.composing = false
    this.rendering = false
  }
  eq(other) { return other.raw === this.raw && other.from === this.from && other.row === this.row }
  ignoreEvent(event) {
    const t = event.target
    const inCell = t && t.closest && t.closest('td,th')
    if (inCell && this.dom && this.dom.contains(inCell)) {
      return true
    }
    // selectionchange/focus events target the document; keep CM out while the
    // caret or focus lives inside this table.
    if (this.dom) {
      if (this.dom.contains(document.activeElement)) return true
      const sel = window.getSelection()
      if (sel && sel.anchorNode && this.dom.contains(sel.anchorNode)) return true
    }
    return false
  }
  cellAt(r, c) { return this.model.cells.find(x => x.r === r && x.c === c) }
  cellByKey(key) { const [r, c] = key.split(':').map(Number); return this.cellAt(r, c) }
  keyOf(td) { return td.dataset.r + ':' + td.dataset.c }
  caretOffset(td) {
    const sel = window.getSelection()
    if (!sel.rangeCount || !td.contains(sel.anchorNode)) return 0
    const range = sel.getRangeAt(0).cloneRange()
    range.selectNodeContents(td)
    range.setEnd(sel.anchorNode, sel.anchorOffset)
    return range.toString().length
  }
  placeCaret(td, offset) {
    const walker = document.createTreeWalker(td, NodeFilter.SHOW_TEXT)
    let node, last = null, remaining = offset
    while ((node = walker.nextNode())) {
      last = node
      if (remaining <= node.nodeValue.length) {
        const range = document.createRange()
        range.setStart(node, remaining); range.collapse(true)
        const sel = window.getSelection()
        sel.removeAllRanges()
        sel.addRange(range)
        // Setting the selection inside a nested editable moves focus to the
        // outer editor; pull it back so the cell keeps receiving input.
        td.focus({ preventScroll: true })
        return
      }
      remaining -= node.nodeValue.length
    }
    const range = document.createRange()
    if (last) { range.setStart(last, last.nodeValue.length) } else { range.setStart(td, 0) }
    range.collapse(true)
    const sel = window.getSelection(); sel.removeAllRanges(); sel.addRange(range)
    td.focus({ preventScroll: true })
  }
  focusCell(view, td, offset) {
    if (!td) return
    this.focused = this.keyOf(td)
    this.render(view)
    const fresh = this.dom.querySelector(`[data-r="${td.dataset.r}"][data-c="${td.dataset.c}"]`) || td
    fresh.focus({ preventScroll: true })
    this.placeCaret(fresh, offset == null ? fresh.textContent.length : offset)
  }
  caretFromPoint(event, td) {
    let node = null, offset = 0
    if (document.caretRangeFromPoint) {
      const range = document.caretRangeFromPoint(event.clientX, event.clientY)
      if (range) { node = range.startContainer; offset = range.startOffset }
    } else if (document.caretPositionFromPoint) {
      const pos = document.caretPositionFromPoint(event.clientX, event.clientY)
      if (pos) { node = pos.offsetNode; offset = pos.offset }
    }
    if (!node || !td.contains(node)) return td.textContent.length
    const range = document.createRange()
    range.selectNodeContents(td)
    range.setEnd(node, offset)
    return range.toString().length
  }
  commit(view, td) {
    if (!td || this.composing) return
    const cell = this.cellByKey(this.keyOf(td))
    if (!cell || !cell.valid) return
    const text = td.textContent.replace(/\r/g, '').replace(/\n/g, ' ')
      .replace(/\\?\|/g, '\\|')
    if (text === cell.raw) return
    const caret = this.caretOffset(td)
    const pos = Math.min(cell.from + caret, cell.from + text.length)
    view.dispatch({
      changes: { from: cell.from, to: cell.to, insert: text },
      selection: { anchor: pos },
      userEvent: 'input.type'
    })
    this.pending = { key: this.keyOf(td), offset: caret }
  }
  // Run a native editing command inside the focused cell so the browser keeps
  // the caret and fires an input event that commits the change to the source.
  exec(command, value) {
    try { return document.execCommand(command, false, value) } catch { return false }
  }
  selectAll(td) {
    const range = document.createRange()
    range.selectNodeContents(td)
    const sel = window.getSelection()
    sel.removeAllRanges(); sel.addRange(range)
    td.focus({ preventScroll: true })
  }
  move(view, td, dr, dc) {
    let r = +td.dataset.r + dr, c = +td.dataset.c + dc
    const last = this.model.rows - 1
    if (dr === 0) {
      if (c >= this.model.cols) { c = 0; r++ }
      if (c < 0) { c = this.model.cols - 1; r-- }
    }
    if (r > last) { this.addRow(view); return }
    if (r < 0 || c < 0 || c >= this.model.cols) return
    const target = this.dom.querySelector(`[data-r="${r}"][data-c="${c}"]`)
    this.focusCell(view, target, 0)
  }
  addRow(view) {
    const last = this.model.rowText[this.model.rows - 1] || ''
    const lead = (last.match(/^\s*/) || [''])[0]
    const blank = lead + '|' + '  |'.repeat(this.model.cols)
    const insertAt = this.from + this.raw.length
    this.focused = this.model.rows + ':0'
    this.pending = { key: this.model.rows + ':0', offset: 0 }
    view.dispatch({
      changes: { from: insertAt, insert: '\n' + blank },
      selection: { anchor: insertAt + 1 },
      userEvent: 'input.type'
    })
  }
  // Rewrite the whole table source for structural edits (insert/delete rows and
  // columns). The delimiter row is rebuilt so its column count stays in sync.
  rewrite(view, rows) {
    const text = rows.join('\n')
    view.dispatch({
      changes: { from: this.from, to: this.from + this.raw.length, insert: text },
      selection: { anchor: this.from },
      userEvent: 'input.type'
    })
  }
  // Structural edits driven from the context menu. `r`/`c` are rendered cell
  // indices (header row = 0). Lines: 0 header, 1 delimiter, 2+ body rows.
  tableCommand(view, action, r, c) {
    const lines = this.raw.split('\n')
    if (lines.length < 2) return
    const cols = this.model.cols
    const aligns = splitRow(lines[1]).map(s => {
      const l = s.startsWith(':'), rt = s.endsWith(':')
      return l && rt ? ':---:' : rt ? '---:' : l ? ':---' : '---'
    })
    const bodyLine = r === 0 ? null : r + 1
    const blankRow = '|' + '  |'.repeat(cols)
    if (action === 'rowAbove' || action === 'rowBelow') {
      const at = action === 'rowAbove' ? (bodyLine == null ? 2 : bodyLine) : (bodyLine == null ? 2 : bodyLine + 1)
      lines.splice(at, 0, blankRow)
      this.rewrite(view, lines)
      return
    }
    if (action === 'rowDelete') {
      if (bodyLine == null) return
      lines.splice(bodyLine, 1)
      if (lines.length <= 2) { this.rewrite(view, lines); return }
      this.rewrite(view, lines)
      return
    }
    if (action === 'colLeft' || action === 'colRight') {
      const at = action === 'colLeft' ? c : c + 1
      const next = lines.map((line, i) => {
        const cells = splitRow(line)
        if (i === 1) { cells.splice(at, 0, '---'); return '|' + cells.join('|') + '|' }
        cells.splice(at, 0, i === 0 ? ' ' : ' ')
        return '|' + cells.join('|') + '|'
      })
      this.rewrite(view, next)
      return
    }
    if (action === 'colDelete') {
      if (cols <= 1) {
        view.dispatch({ changes: { from: this.from, to: this.from + this.raw.length, insert: '' },
          selection: { anchor: this.from }, userEvent: 'input.type' })
        return
      }
      const next = lines.map((line, i) => {
        const cells = splitRow(line)
        cells.splice(c, 1)
        return '|' + cells.join('|') + '|'
      })
      this.rewrite(view, next)
      return
    }
  }
  render(view) {
    const dom = this.dom
    if (!dom) return
    this.rendering = true
    dom.__raw = this.raw
    dom.__row = this.row
    const active = this.focused
    // Keep the focused cell's live DOM node so typing does not reset the caret.
    const oldTable = dom.querySelector('table')
    const keep = {}
    let keepCaret = null
    if (oldTable && active) {
      const [ar, ac] = active.split(':')
      const node = oldTable.querySelector(`[data-r="${ar}"][data-c="${ac}"]`)
      if (node && node.classList.contains('cell-source')) {
        keep[active] = node
        if (dom.contains(document.activeElement) && node.contains(window.getSelection().anchorNode))
          keepCaret = this.caretOffset(node)
      }
    }
    const table = document.createElement('table')
    const thead = document.createElement('thead'), tbody = document.createElement('tbody')
    const rowEls = []
    for (const cell of this.model.cells) {
      let tr = rowEls[cell.r]
      if (!tr) {
        tr = document.createElement('tr')
        rowEls[cell.r] = tr
        ;(cell.head ? thead : tbody).append(tr)
      }
      const editing = active === cell.r + ':' + cell.c
      const key = cell.r + ':' + cell.c
      let td = keep[key]
      if (td && td.textContent !== cell.raw) td = null
      if (!td) {
        td = document.createElement(cell.head ? 'th' : 'td')
        td.dataset.r = cell.r; td.dataset.c = cell.c
        if (cell.align) td.style.textAlign = cell.align
        td.setAttribute('contenteditable', 'true')
        td.setAttribute('spellcheck', 'false')
        td.setAttribute('tabindex', '0')
        if (editing) { td.classList.add('cell-source'); td.textContent = cell.raw }
        else td.innerHTML = cellHTML(cell)
      }
      tr.append(td)
    }
    table.append(thead, tbody)
    dom.replaceChildren()
    dom.append(table)
    this.resize(view)
    if (keep[active] && keepCaret != null && !this.pending) {
      const td = keep[active]
      td.focus({ preventScroll: true })
      this.placeCaret(td, keepCaret)
    }
    if (this.pending) {
      const { key, offset } = this.pending
      this.pending = null
      const td = dom.querySelector(`[data-r="${key.split(':')[0]}"][data-c="${key.split(':')[1]}"]`)
      if (td) { td.focus({ preventScroll: true }); this.placeCaret(td, offset) }
    }
    this.rendering = false
  }
  resize(view) {
    const dom = this.dom
    if (!dom || !dom.isConnected) return
    const row = this.row || 40
    dom.style.height = 'auto'
    dom.style.height = Math.max(row, Math.ceil(dom.offsetHeight / row) * row) + 'px'
    view?.requestMeasure()
  }
  bind(view) {
    const dom = this.dom
    // Handlers delegate to the live widget instance stored on the element, so
    // they keep working after CodeMirror swaps in a fresh instance on edit.
    const self = () => dom.__widget || this
    dom.addEventListener('mousedown', event => {
      const td = event.target.closest('td,th')
      if (!td || !dom.contains(td)) return
      const w = self()
      const offset = w.caretFromPoint(event, td)
      event.preventDefault()
      w.focusCell(view, td, offset)
    })
    dom.addEventListener('contextmenu', event => {
      const td = event.target.closest('td,th')
      if (!td || !dom.contains(td)) { tableContext.widget = null; return }
      const w = self()
      tableContext.widget = w
      tableContext.r = +td.dataset.r
      tableContext.c = +td.dataset.c
    })
    dom.addEventListener('input', event => {
      const td = event.target.closest('td,th')
      if (td) self().commit(view, td)
    })
    dom.addEventListener('compositionstart', () => { self().composing = true })
    dom.addEventListener('compositionend', event => {
      const w = self()
      w.composing = false
      const td = event.target.closest('td,th')
      if (td) w.commit(view, td)
    })
    dom.addEventListener('keydown', event => {
      const td = event.target.closest('td,th')
      if (!td || !dom.contains(td)) return
      const w = self()
      const mod = event.ctrlKey || event.metaKey
      const key = event.key
      const stop = () => { event.preventDefault(); event.stopPropagation() }
      if (mod && !event.altKey && key.toLowerCase() === 'z') {
        stop()
        w.pending = { key: w.keyOf(td), offset: w.caretOffset(td) }
        if (event.shiftKey) redo(view); else undo(view)
        return
      }
      if (mod && !event.altKey && key.toLowerCase() === 'y') {
        stop()
        w.pending = { key: w.keyOf(td), offset: w.caretOffset(td) }
        redo(view)
        return
      }
      if (mod && key.toLowerCase() === 'a') { stop(); w.selectAll(td); return }
      if (key === 'Tab') {
        event.preventDefault(); event.stopPropagation()
        w.move(view, td, 0, event.shiftKey ? -1 : 1)
      } else if (key === 'Enter' && !event.shiftKey) {
        event.preventDefault(); event.stopPropagation()
        w.move(view, td, 1, 0)
      } else if (key === 'Enter' && event.shiftKey) {
        event.preventDefault(); event.stopPropagation()
        w.exec('insertText', ' ')
      } else if (key === 'Backspace') {
        stop(); w.exec('delete'); return
      } else if (key === 'Delete') {
        stop(); w.exec('forwardDelete'); return
      } else if (key === 'Escape') {
        event.preventDefault(); event.stopPropagation()
        w.focused = null
        const cell = w.cellByKey(w.keyOf(td))
        w.render(view)
        view.dispatch({ selection: { anchor: cell ? cell.from : w.from } })
        view.focus()
      } else if (key.length === 1 && !mod && !event.altKey) {
        // Printable character: insert natively so the caret stays in the cell
        // and the resulting input event commits to the markdown source.
        stop(); w.exec('insertText', key)
      }
    })
    dom.addEventListener('focusout', event => {
      const w = self()
      if (w.rendering || dom.contains(event.relatedTarget)) return
      // The focused cell can be replaced during a commit; only leave source
      // mode once focus has genuinely settled outside the table.
      setTimeout(() => {
        if (dom.contains(document.activeElement)) return
        const cur = self()
        if (cur.rendering || cur.focused === null) return
        cur.focused = null
        cur.render(view)
      }, 0)
    })
  }
  toDOM(view) {
    const dom = document.createElement('div')
    dom.className = 'widget prose live-table'
    // A non-editable island keeps each cell's focus and caret from bubbling up
    // to the editor's own contenteditable surface.
    dom.setAttribute('contenteditable', 'false')
    this.dom = dom
    dom.__widget = this
    this.bind(view)
    this.render(view)
    requestAnimationFrame(() => this.resize(view))
    return dom
  }
  updateDOM(dom, view) {
    this.dom = dom
    const prev = dom.__widget
    if (prev && prev !== this) {
      this.focused = prev.focused
      this.pending = prev.pending
      this.composing = prev.composing
    }
    dom.__widget = this
    if (dom.__raw !== this.raw || dom.__row !== this.row) this.render(view)
    return true
  }
}

// A fenced code block stays highlighted while the caret is inside it. Clicking
// the block edits its source in place; only the inner content lines are mapped
// back to the document, so the opening/closing fences and language survive.
class LiveCode extends WidgetType {
  constructor(raw, from, row = 40) {
    super()
    this.raw = raw
    this.from = from
    this.row = row
    const lines = raw.split('\n')
    this.lang = (lines[0].match(/^`{3,}\s*(\S*)/) || ['', ''])[1]
    this.contentFrom = from + lines[0].length + 1
    this.content = lines.slice(1, lines.length - 1).join('\n')
    this.contentTo = this.contentFrom + this.content.length
    this.focused = false
    this.pending = null
    this.composing = false
    this.rendering = false
  }
  eq(other) { return other.raw === this.raw && other.from === this.from && other.row === this.row }
  ignoreEvent(event) {
    const t = event.target
    if (t && t.closest && t.closest('pre') && this.dom && this.dom.contains(t)) return true
    if (this.dom) {
      if (this.dom.contains(document.activeElement)) return true
      const sel = window.getSelection()
      if (sel && sel.anchorNode && this.dom.contains(sel.anchorNode)) return true
    }
    return false
  }
  caretOffset(pre) {
    const sel = window.getSelection()
    if (!sel.rangeCount || !pre.contains(sel.anchorNode)) return 0
    const range = sel.getRangeAt(0).cloneRange()
    range.selectNodeContents(pre)
    range.setEnd(sel.anchorNode, sel.anchorOffset)
    const frag = range.cloneContents()
    const holder = document.createElement('div')
    holder.append(frag)
    return codeText(holder).length
  }
  placeCaret(pre, offset) {
    // Walk text and <br> nodes so an offset counts newlines like codeText does.
    let remaining = offset, lastNode = pre, lastOffset = 0
    const visit = node => {
      if (remaining < 0) return
      if (node.nodeType === 3) {
        if (remaining <= node.nodeValue.length) {
          lastNode = node; lastOffset = remaining; remaining = -1
        } else { remaining -= node.nodeValue.length; lastNode = node; lastOffset = node.nodeValue.length }
      } else if (node.nodeName === 'BR') {
        if (remaining === 0) { lastNode = node.parentNode; lastOffset = [...node.parentNode.childNodes].indexOf(node) + 1; remaining = -1 }
        else { remaining -= 1; lastNode = node.parentNode; lastOffset = [...node.parentNode.childNodes].indexOf(node) + 1 }
      } else {
        for (const child of node.childNodes) { visit(child); if (remaining < 0) return }
        lastNode = node; lastOffset = node.childNodes.length
      }
    }
    for (const child of pre.childNodes) { visit(child); if (remaining < 0) break }
    const range = document.createRange()
    range.setStart(lastNode, Math.min(lastOffset, lastNode.nodeType === 3 ? lastNode.nodeValue.length : lastNode.childNodes.length))
    range.collapse(true)
    const sel = window.getSelection(); sel.removeAllRanges(); sel.addRange(range)
    pre.focus({ preventScroll: true })
  }
  caretFromPoint(event, pre) {
    let node = null, offset = 0
    if (document.caretRangeFromPoint) {
      const range = document.caretRangeFromPoint(event.clientX, event.clientY)
      if (range) { node = range.startContainer; offset = range.startOffset }
    } else if (document.caretPositionFromPoint) {
      const pos = document.caretPositionFromPoint(event.clientX, event.clientY)
      if (pos) { node = pos.offsetNode; offset = pos.offset }
    }
    if (!node || !pre.contains(node)) return pre.textContent.length
    const range = document.createRange()
    range.selectNodeContents(pre)
    range.setEnd(node, offset)
    const holder = document.createElement('div')
    holder.append(range.cloneContents())
    return codeText(holder).length
  }
  commit(view, pre) {
    if (!pre || this.composing) return
    const text = codeText(pre).replace(/\r/g, '')
    if (text === this.content) return
    const caret = this.caretOffset(pre)
    const pos = Math.min(this.contentFrom + caret, this.contentFrom + text.length)
    view.dispatch({
      changes: { from: this.contentFrom, to: this.contentTo, insert: text },
      selection: { anchor: pos },
      userEvent: 'input.type'
    })
    this.pending = { offset: caret }
  }
  exec(command, value) {
    try { return document.execCommand(command, false, value) } catch { return false }
  }
  selectAll(pre) {
    const range = document.createRange()
    range.selectNodeContents(pre)
    const sel = window.getSelection()
    sel.removeAllRanges(); sel.addRange(range)
    pre.focus({ preventScroll: true })
  }
  focusBlock(view, offset) {
    this.focused = true
    this.render(view)
    const pre = this.dom.querySelector('pre')
    if (pre) { pre.focus({ preventScroll: true }); this.placeCaret(pre, offset == null ? pre.textContent.length : offset) }
  }
  render(view) {
    const dom = this.dom
    if (!dom) return
    this.rendering = true
    dom.__raw = this.raw
    dom.__row = this.row
    const oldPre = dom.querySelector('pre')
    let keep = null, keepCaret = null
    if (this.focused && oldPre && oldPre.classList.contains('code-source')) {
      keep = oldPre
      if (dom.contains(document.activeElement) && oldPre.contains(window.getSelection().anchorNode))
        keepCaret = this.caretOffset(oldPre)
    }
    dom.replaceChildren()
    if (this.focused) {
      const pre = (keep && codeText(keep) === this.content) ? keep : document.createElement('pre')
      if (!keep || codeText(keep) !== this.content) {
        pre.className = 'code-source'
        pre.setAttribute('contenteditable', 'true')
        pre.setAttribute('spellcheck', 'false')
        pre.setAttribute('tabindex', '0')
        pre.textContent = this.content
      }
      dom.append(pre)
    } else {
      const wrap = document.createElement('div')
      wrap.innerHTML = render(this.raw)
      while (wrap.firstChild) dom.append(wrap.firstChild)
      if (this.lang === 'mermaid') diagrams(dom).then(() => this.resize(view))
    }
    this.resize(view)
    if (this.focused) {
      const pre = dom.querySelector('pre')
      if (this.pending) { const { offset } = this.pending; this.pending = null; if (pre) { pre.focus({ preventScroll: true }); this.placeCaret(pre, offset) } }
      else if (keep && keepCaret != null && pre) { pre.focus({ preventScroll: true }); this.placeCaret(pre, keepCaret) }
    }
    this.rendering = false
  }
  resize(view) {
    const dom = this.dom
    if (!dom || !dom.isConnected) return
    const row = this.row || 40
    dom.style.height = 'auto'
    dom.style.height = Math.max(row, Math.ceil(dom.offsetHeight / row) * row) + 'px'
    view?.requestMeasure()
  }
  bind(view) {
    const dom = this.dom
    const self = () => dom.__widget || this
    dom.addEventListener('mousedown', event => {
      const pre = event.target.closest('pre')
      if (!pre || !dom.contains(pre)) return
      const w = self()
      const offset = pre.classList.contains('code-source') ? w.caretOffset(pre) : w.caretFromPoint(event, pre)
      event.preventDefault()
      w.focusBlock(view, offset)
    })
    dom.addEventListener('input', event => {
      const pre = event.target.closest('pre')
      if (pre) self().commit(view, pre)
    })
    dom.addEventListener('compositionstart', () => { self().composing = true })
    dom.addEventListener('compositionend', event => {
      const w = self()
      w.composing = false
      const pre = event.target.closest('pre')
      if (pre) w.commit(view, pre)
    })
    dom.addEventListener('keydown', event => {
      const pre = event.target.closest('pre')
      if (!pre || !dom.contains(pre)) return
      const w = self()
      const mod = event.ctrlKey || event.metaKey
      const key = event.key
      const stop = () => { event.preventDefault(); event.stopPropagation() }
      if (mod && !event.altKey && key.toLowerCase() === 'z') {
        stop(); w.pending = { offset: w.caretOffset(pre) }
        if (event.shiftKey) redo(view); else undo(view)
        return
      }
      if (mod && !event.altKey && key.toLowerCase() === 'y') {
        stop(); w.pending = { offset: w.caretOffset(pre) }; redo(view); return
      }
      if (mod && key.toLowerCase() === 'a') { stop(); w.selectAll(pre); return }
      if (key === 'Enter') {
        stop(); w.exec('insertText', '\n'); return
      }
      if (key === 'Tab') { stop(); w.exec('insertText', '  '); return }
      if (key === 'Backspace') { stop(); w.exec('delete'); return }
      if (key === 'Delete') { stop(); w.exec('forwardDelete'); return }
      if (key === 'Escape') {
        stop()
        w.focused = false
        w.render(view)
        view.dispatch({ selection: { anchor: w.contentFrom } })
        view.focus()
        return
      }
      if (key.length === 1 && !mod && !event.altKey) { stop(); w.exec('insertText', key) }
    })
    dom.addEventListener('focusout', event => {
      const w = self()
      if (w.rendering || dom.contains(event.relatedTarget)) return
      setTimeout(() => {
        if (dom.contains(document.activeElement)) return
        const cur = self()
        if (cur.rendering || !cur.focused) return
        cur.focused = false
        cur.render(view)
      }, 0)
    })
  }
  toDOM(view) {
    const dom = document.createElement('div')
    dom.className = 'widget prose live-code'
    dom.setAttribute('contenteditable', 'false')
    this.dom = dom
    dom.__widget = this
    this.bind(view)
    this.render(view)
    requestAnimationFrame(() => this.resize(view))
    return dom
  }
  updateDOM(dom, view) {
    this.dom = dom
    const prev = dom.__widget
    if (prev && prev !== this) {
      this.focused = prev.focused
      this.pending = prev.pending
      this.composing = prev.composing
    }
    dom.__widget = this
    if (dom.__raw !== this.raw || dom.__row !== this.row) this.render(view)
    return true
  }
}

function decorations(state) {
  if (state.field(editMode) !== 'live') return Decoration.none
  const row = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--row')) || 40
  const { doc } = state
  const selection = state.selection.main
  const active = doc.lineAt(selection.head).number
  const ranges = []
  const add = (from, to, style) => {
    if (from < to) ranges.push(Decoration.mark(style).range(from, to))
  }
  const replace = (from, to, widget, block = false) =>
    ranges.push(Decoration.replace({ widget, block }).range(from, to))
  const mark = (from, to) => add(from, to, { class: 'marker' })
  const inline = { StrongEmphasis: 'strong', Emphasis: 'em', Strikethrough: 's', InlineCode: 'code' }
  const protectedLines = new Set()
  syntaxTree(state).iterate({ enter({ name, from, to }) {
    const line = doc.lineAt(from)
    const editing = active >= line.number && active <= doc.lineAt(to).number
    if (name === 'Table') {
      for (let n = line.number; n <= doc.lineAt(to).number; ++n) protectedLines.add(n)
      replace(from, to, new LiveTable(doc.sliceString(from, to), from, row), true)
      return false
    }
    if (name === 'FencedCode') {
      for (let n = line.number; n <= doc.lineAt(to).number; ++n) protectedLines.add(n)
      replace(from, to, new LiveCode(doc.sliceString(from, to), from, row), true)
      return false
    }
    if (name === 'HorizontalRule') {
      for (let n = line.number; n <= doc.lineAt(to).number; ++n) protectedLines.add(n)
      if (!editing && selection.empty) replace(from, to, new Fragment(doc.sliceString(from, to), true, row), true)
      else add(from, to, { class: 'inline-code' })
      return false
    }
    if (name === 'TaskMarker') {
      replace(from, to, new Check(doc.sliceString(from, to).toLowerCase() === '[x]'))
      return false
    }
    if (name.startsWith('ATXHeading') || name.startsWith('SetextHeading')) {
      const size = Math.max(1, 1.5 - (Number(name.slice(-1)) - 1) * .16)
      add(from, to, { class: 'heading-line', attributes: { style: `font-size:min(${size}em,31px)` } })
    }
    if (name === 'QuoteMark') ranges.push(Decoration.line({ class: 'quoted' }).range(line.from))
    if (inline[name]) add(from, to, { tagName: inline[name] })
    if (name === 'InlineCode') protectedLines.add(line.number)
    if (name === 'Link' || name === 'Image') {
      if (!editing && selection.empty) replace(from, to, new Fragment(doc.sliceString(from, to)))
      else add(from, to, { class: 'doc-link' })
      return false
    }
    if (/^(HeaderMark|EmphasisMark|StrikethroughMark|CodeMark)$/.test(name)) {
      if (editing || !selection.empty) mark(from, to)
      else replace(from, to, undefined)
    }
  } })
  if (selection.empty) {
    for (let line = 1; line <= doc.lines; line++) {
      if (protectedLines.has(line)) continue
      const { from, text } = doc.line(line)
      if (text.trim() === '$$') {
        let end = line + 1
        while (end <= doc.lines && !protectedLines.has(end) && doc.line(end).text.trim() !== '$$') end++
        if (end <= doc.lines && !protectedLines.has(end)) {
          const to = doc.line(end).to
          if (active < line || active > end) replace(from, to, new Fragment(doc.sliceString(from, to), true, row), true)
          line = end
          continue
        }
      }
      if (line === active) continue
      for (const match of text.matchAll(/\$\$.+?\$\$|(?<!\\)\$[^$\n]+?\$|==[^=]+?==|<(u|span|sup|sub)\b[^>]*>.*?<\/\1>/gi)) {
        const pos = from + match.index
        replace(pos, pos + match[0].length, new Fragment(match[0]))
      }
    }
  }
  return Decoration.set(ranges, true)
}

export const live = StateField.define({
  create: decorations,
  update(value, tr) {
    if (tr.docChanged || syntaxTree(tr.startState) !== syntaxTree(tr.state) ||
      tr.effects.some(e => e.is(refresh))) return decorations(tr.state)
    if (tr.selection) {
      const before = tr.startState.selection.main, after = tr.selection.main
      if (before.empty !== after.empty || tr.newDoc.lineAt(before.head).number !== tr.newDoc.lineAt(after.head).number)
        return decorations(tr.state)
    }
    return value
  },
  provide: field => EditorView.decorations.from(field)
})
