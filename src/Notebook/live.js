import { StateField, StateEffect, EditorState, EditorSelection, findClusterBreak } from '@codemirror/state'
import { Decoration, EditorView, WidgetType } from '@codemirror/view'
import { syntaxTree } from '@codemirror/language'
import { undo, redo, isolateHistory } from '@codemirror/commands'
import { render, diagrams, spanTag } from './markdown.js'
import { cellText, fillCell, imageSource, imageWidth } from './table-images.js'

export const refresh = StateEffect.define()
// Track the DOM island, not a widget instance: every document edit can replace
// the widget, and the native file picker temporarily takes keyboard focus.
export const tableContext = {
  dom: null, r: 0, c: 0, offset: 0,
  get widget() { return this.dom?.isConnected ? this.dom.__widget : null },
  set(td, offset) {
    const active = !!this.dom
    this.dom = td?.closest('.live-table') ?? null
    if (td) {
      this.r = +td.dataset.r
      this.c = +td.dataset.c
      this.offset = offset
    }
    if (active !== !!this.dom) window.chrome?.webview?.postMessage({ type:'tableFocus', active:!!this.dom })
  }
}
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
      const rect = el.getBoundingClientRect()
      const anchor = event.clientX < rect.left + rect.width / 2 ? start : start + this.raw.length
      view.dispatch({ selection: { anchor }, scrollIntoView: true })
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

// Scan the same unescaped delimiters as the GFM parser. Even || and |  |
// have an exact insertion point; searching for cell text cannot locate them.
function rowCells(line, base = 0) {
  const cells = []
  const first = line.search(/\S/)
  let start = line[first] === '|' ? first + 1 : 0
  function add(end) {
    const part = line.slice(start, end)
    const raw = part.trim()
    const padding = raw ? part.length - part.trimStart().length : Math.floor(part.length / 2)
    const from = base + start + padding
    cells.push({ raw, from, to:from + raw.length, openLeft:start === 0, openRight:end === line.length })
  }
  for (let i = start; i < line.length; i++) {
    if (line[i] === '\\') { i++; continue }
    if (line[i] !== '|') continue
    add(i)
    start = i + 1
  }
  if (line.slice(start).trim() || !cells.length) add(line.length)
  return cells
}
const splitRow = line => rowCells(line).map(cell => cell.raw)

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
    const parts = rowCells(text, lineStart)
    for (let c = 0; c < parts.length; c++) {
      cells.push({ r, c, head: li === 0, align: aligns[c] || '', ...parts[c], last:c === parts.length - 1 })
      cols = Math.max(cols, c + 1)
    }
    lineStart += text.length + 1
  }
  return { cells, cols, rows: lines.length - 1, rowText: lines }
}

function normalizeCell(text, trimEnd = true) {
  text = text.replace(/\u00a0/g,' ').replace(/[\r\n]+/g,' ').trimStart()
  return (trimEnd ? text.trimEnd() : text)
    .replace(/(\\*)\|/g, (all, slashes) => slashes.length % 2 ? all : slashes + '\\|')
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
  caretOffset(td, source = false) {
    const sel = window.getSelection()
    if (!sel.rangeCount || !td.contains(sel.focusNode)) return cellText(td).length
    const range = document.createRange()
    range.selectNodeContents(td)
    range.setEnd(sel.focusNode, sel.focusOffset)
    const text = cellText(range.cloneContents())
    return (source ? normalizeCell(text, false) : text).length
  }
  placeCaret(td, offset) {
    td.focus({ preventScroll:true })
    const range = document.createRange()
    range.selectNodeContents(td)
    range.collapse(false)
    for (const node of td.childNodes) {
      const size = cellText(node).length
      if (offset <= size) {
        if (node.nodeType === Node.TEXT_NODE) range.setStart(node, Math.max(0, offset))
        else if (offset === 0) range.setStartBefore(node)
        else range.setStartAfter(node)
        break
      }
      offset -= size
    }
    range.collapse(true)
    const sel = window.getSelection()
    sel.removeAllRanges(); sel.addRange(range)
    tableContext.set(td, this.caretOffset(td, true))
  }
  focusCell(view, td, offset) {
    if (!td) return
    if (this.composing && document.activeElement !== td) {
      // Chromium finishes the IME session on blur. Repainting the old cell
      // first would discard its composition and suppress compositionend.
      document.activeElement.blur()
      if (this.dom.__widget !== this) return this.dom.__widget.focusCell(view, td, offset)
    }
    this.focused = this.keyOf(td)
    this.render(view)
    this.placeCaret(td, offset ?? cellText(td).length)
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
    if (!node || !td.contains(node)) return cellText(td).length
    const range = document.createRange()
    range.selectNodeContents(td)
    range.setEnd(node, offset)
    return cellText(range.cloneContents()).length
  }
  commit(view, td) {
    if (!td || this.composing) return
    const cell = this.cellByKey(this.keyOf(td))
    if (!cell) return
    const text = normalizeCell(cellText(td))
    const caret = this.caretOffset(td, true)
    tableContext.set(td, caret)
    if (text !== cell.raw) this.write(view, cell, text, caret, 'input.type')
  }
  write(view, cell, text, caret, userEvent) {
    // Without outer pipes, clearing an edge cell would turn its neighbour's
    // separator into the table boundary, dropping a column or the whole table.
    const left = !text && cell.openLeft ? '|' : ''
    const right = !text && cell.openRight ? '|' : ''
    const pad = text.endsWith('\\') && view.state.sliceDoc(cell.to, cell.to + 1) === '|' ? ' ' : ''
    view.dispatch({
      changes: { from: cell.from, to: cell.to, insert: left + text + pad + right },
      selection: { anchor: cell.from + left.length + Math.min(caret, text.length) },
      annotations: userEvent !== 'input.type' || (cell.raw.match(/nbimg:/g)?.length ?? 0) !== (text.match(/nbimg:/g)?.length ?? 0)
        ? isolateHistory.of('full') : undefined,
      userEvent
    })
  }
  insert(view, value) {
    const { r, c, offset } = tableContext
    const td = this.dom.querySelector('[data-r="'+r+'"][data-c="'+c+'"]')
    if (!td) return
    if (document.activeElement !== td || !td.classList.contains('cell-source')) this.focusCell(view, td, offset)
    this.exec('insertText', value.replace(/[\r\n]+/g, ' '))
  }
  insertImage(view, id) {
    const { r, c, offset } = tableContext
    const cell = this.cellAt(r, c)
    if (!cell) return
    const td = this.dom.firstElementChild.rows[r].cells[c]
    const pos = td === document.activeElement ? this.caretOffset(td, true) : offset
    const at = Math.min(cell.raw.length, pos)
    const picture = imageSource(id, imageWidth(Math.min(200, td.clientWidth - 32)))
    this.focused = this.keyOf(td)
    this.pending = {key:this.focused, offset:at + picture.length}
    this.write(view, cell, cell.raw.slice(0, at) + picture + cell.raw.slice(at), this.pending.offset, 'input.paste')
  }
  changePicture(view, frame, value) {
    const td = frame.closest('td,th')
    const cell = this.cellByKey(this.keyOf(td))
    const pictures = [...td.querySelectorAll('.cell-picture')]
    let at = 0
    for (const img of pictures) {
      at = cell.raw.indexOf(img.dataset.source, at)
      if (at < 0) return
      if (img === frame) break
      at += img.dataset.source.length
    }
    const text = cell.raw.slice(0, at) + value + cell.raw.slice(at + frame.dataset.source.length)
    this.focused = this.keyOf(td)
    this.pending = { key:this.focused, offset:at + value.length }
    this.write(view, cell, text, this.pending.offset, value ? 'resize' : 'delete')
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
      annotations: isolateHistory.of('full'),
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
      annotations: isolateHistory.of('full'),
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
      this.rewrite(view, lines)
      return
    }
    if (action === 'colLeft' || action === 'colRight') {
      const at = action === 'colLeft' ? c : c + 1
      const next = lines.map((line, i) => {
        const cells = splitRow(line)
        if (i === 1) { cells.splice(at, 0, '---'); return '|' + cells.join('|') + '|' }
        cells.splice(at, 0, ' ')
        return '|' + cells.join('|') + '|'
      })
      this.rewrite(view, next)
      return
    }
    if (action === 'colDelete') {
      if (cols <= 1) {
        view.dispatch({ changes: { from: this.from, to: this.from + this.raw.length, insert: '' },
          selection: { anchor: this.from }, annotations: isolateHistory.of('full'), userEvent: 'input.type' })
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
    // Never detach a focused contenteditable while the browser is typing. A
    // replacement loses IME composition, selection and not-yet-internal spaces.
    const table = dom.firstElementChild
    const head = table.tHead, body = table.tBodies[0]
    while (body.rows.length > this.model.rows - 1) body.deleteRow(-1)
    let tr
    for (const cell of this.model.cells) {
      if (cell.c === 0) {
        const group = cell.head ? head : body
        tr = group.rows[Math.max(0, cell.r - 1)] || group.insertRow()
      }
      let td = tr.cells[cell.c]
      if (!td) {
        td = document.createElement(cell.head ? 'th' : 'td')
        td.dataset.r = cell.r; td.dataset.c = cell.c
        td.contentEditable = 'true'
        td.spellcheck = false
        td.tabIndex = 0
        tr.append(td)
      }
      const editing = this.focused === this.keyOf(td)
      const wasEditing = td.classList.contains('cell-source')
      if (editing !== wasEditing || td.__raw !== cell.raw) {
        const sameInput = editing && wasEditing && normalizeCell(cellText(td)) === cell.raw
        if (!sameInput || this.pending) fillCell(td, cell.raw, editing, editing ? '' : cellHTML(cell))
        td.__raw = cell.raw
        td.classList.toggle('cell-source', editing)
      }
      td.style.textAlign = cell.align
      if (cell.last) while (tr.cells.length > cell.c + 1) tr.deleteCell(-1)
    }
    this.resize(view)
    if (this.pending) {
      const { key, offset } = this.pending
      this.pending = null
      const [r, c] = key.split(':')
      const td = table.rows[r]?.cells[c]
      if (td) this.placeCaret(td, offset)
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
    dom.addEventListener('load', e => { if (e.target.matches('img')) self().resize(view) }, true)
    dom.addEventListener('pointerdown', event => {
      const handle = event.target.closest('.cell-resize')
      if (!handle || event.button) return
      event.preventDefault()
      const frame = handle.closest('.cell-picture')
      const rect = frame.getBoundingClientRect()
      const zoom = rect.width / frame.offsetWidth || 1
      const start = frame.style.width
      handle.setPointerCapture(event.pointerId)
      frame.classList.add('resizing')
      handle.onpointermove = move => {
        if (move.pointerId !== event.pointerId) return
        const dx = move.clientX - event.clientX, dy = move.clientY - event.clientY
        const delta = (Math.abs(dx) >= Math.abs(dy) ? dx : dy * rect.width / Math.max(1,rect.height)) / zoom
        frame.style.width = imageWidth(rect.width / zoom + delta) + 'px'
        self().resize(view)
      }
      handle.onlostpointercapture = handle.onpointerup = handle.onpointercancel = end => {
        handle.onpointermove = handle.onpointerup = handle.onlostpointercapture = handle.onpointercancel = null
        frame.classList.remove('resizing')
        if (end.type !== 'pointerup') frame.style.width = start
        if (frame.style.width !== start)
          self().changePicture(view, frame, imageSource(frame.dataset.id, parseInt(frame.style.width)))
        else self().resize(view)
      }
    })
    dom.addEventListener('click', event => {
      if (event.target.closest('.cell-remove'))
        self().changePicture(view, event.target.closest('.cell-picture'), '')
    })
    dom.addEventListener('mousedown', event => {
      const td = event.target.closest('td,th')
      if (!td || !dom.contains(td)) return
      const w = self()
      if (event.target.closest('button')) { event.preventDefault(); return }
      if (event.button === 2 && td === document.activeElement && !window.getSelection().isCollapsed) {
        event.preventDefault()
        return
      }
      if (td === document.activeElement && !event.button && !event.target.closest('.cell-picture')) return
      const offset = w.caretFromPoint(event, td)
      event.preventDefault()
      w.focusCell(view, td, offset)
    })
    dom.addEventListener('contextmenu', event => {
      const td = event.target.closest('td,th')
      if (!td || !dom.contains(td)) { tableContext.set(null); return }
      tableContext.set(td, self().caretOffset(td, true))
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
      if (event.isComposing || w.composing || event.keyCode === 229) return
      const mod = event.ctrlKey || event.metaKey
      const key = event.key
      const stop = () => { event.preventDefault(); event.stopPropagation() }
      if (mod && !event.altKey && key.toLowerCase() === 'z') {
        stop()
        w.pending = { key: w.keyOf(td), offset: w.caretOffset(td) }
        if (!(event.shiftKey ? redo(view) : undo(view))) w.pending = null
        return
      }
      if (mod && !event.altKey && key.toLowerCase() === 'y') {
        stop()
        w.pending = { key: w.keyOf(td), offset: w.caretOffset(td) }
        if (!redo(view)) w.pending = null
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
        tableContext.set(null)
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
      if (w.composing && !w.rendering) {
        w.composing = false
        w.commit(view, event.target.closest('td,th'))
      }
      if (w.rendering || dom.contains(event.relatedTarget)) return
      if (tableContext.dom === dom && event.target.classList.contains('cell-source') &&
          event.target.contains(window.getSelection().focusNode))
        tableContext.offset = w.caretOffset(event.target, true)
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
    const table = document.createElement('table')
    table.createTHead(); table.createTBody()
    dom.append(table)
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

const plain = { visible:Decoration.none, hidden:Decoration.none, atomic:Decoration.none, pairs:[] }
function decorations(state) {
  if (state.field(editMode) !== 'live') return plain
  const row = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--row')) || 40
  const { doc } = state
  const ranges = [], hidden = [], objects = [], pairs = [], stack = []
  const add = (from, to, style) => {
    if (from < to) ranges.push(Decoration.mark(style).range(from, to))
  }
  const replace = (from, to, widget, block = false) => {
    const range = Decoration.replace({ widget, block }).range(from, to)
    ranges.push(range)
    if (widget instanceof Fragment) objects.push(range)
  }
  const hide = (from, to, kind) => {
    if (from >= to) return
    const range = Decoration.replace({ kind }).range(from, to)
    hidden.push(range)
    ranges.push(range)
  }
  const inline = { StrongEmphasis: 'strong', Emphasis: 'em', Strikethrough: 's', InlineCode: 'code' }
  const protectedLines = new Set()
  syntaxTree(state).iterate({ enter({ name, from, to, node }) {
    const line = doc.lineAt(from)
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
      replace(from, to, new Fragment(doc.sliceString(from, to), true, row), true)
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
    if (name === 'QuoteMark') {
      ranges.push(Decoration.line({ class: 'quoted' }).range(line.from))
      hide(from, to + (doc.sliceString(to,to+1) === ' ' ? 1 : 0), 'prefix')
    }
    if (name === 'HTMLTag') {
      const raw = doc.sliceString(from, to)
      if (spanTag.exec(raw)?.[0] !== raw) return
      const tag = raw.match(/^<\/?(\w+)/)[1].toLowerCase()
      if (raw[1] !== '/') {
        stack.push({from, to, tag, style:raw.split('"')[1]})
        hide(from, to, 'open')
      } else {
        hide(from, to, 'close')
        const open = stack.at(-1)
        if (open?.tag === tag) {
          stack.pop()
          pairs.push({open, close:{from, to}})
          add(open.to, from, open.style ? {attributes:{style:open.style}} : {tagName:tag})
        }
      }
      return false
    }
    if (inline[name]) add(from, to, { tagName: inline[name] })
    if (name === 'InlineCode') protectedLines.add(line.number)
    if (name === 'Link' || name === 'Image') {
      replace(from, to, new Fragment(doc.sliceString(from, to)))
      return false
    }
    if (name === 'HeaderMark') {
      const prefix = node.parent.from === from
      const spaces = prefix ? line.text.slice(to-line.from).match(/^[ \t]*/)[0].length : 0
      hide(from, to + spaces, prefix ? 'prefix' : 'close')
    }
    if (/^(EmphasisMark|StrikethroughMark|CodeMark)$/.test(name)) {
      const parent = node.parent
      if (parent.from === from) {
        pairs.push({open:{from,to}, close:{from:parent.to-(to-from),to:parent.to}})
      }
      hide(from, to, parent.from === from ? 'open' : 'close')
    }
  } })
  for (let line = 1; line <= doc.lines; line++) {
    if (protectedLines.has(line)) continue
    const { from, text } = doc.line(line)
    if (text.trim() === '$$') {
      let end = line + 1
      while (end <= doc.lines && !protectedLines.has(end) && doc.line(end).text.trim() !== '$$') end++
      if (end <= doc.lines && !protectedLines.has(end)) {
        const to = doc.line(end).to
        replace(from, to, new Fragment(doc.sliceString(from, to), true, row), true)
        line = end
        continue
      }
    }
    for (const match of text.matchAll(/\$\$.+?\$\$|(?<!\\)\$[^$\n]+?\$|==[^=]+?==/g)) {
      const pos = from + match.index, end = pos + match[0].length
      if (match[0].startsWith('==')) {
        hide(pos, pos+2, 'open'); hide(end-2, end, 'close')
        pairs.push({open:{from:pos,to:pos+2},close:{from:end-2,to:end}})
        add(pos+2, end-2, {tagName:'mark'})
      } else replace(pos, end, new Fragment(match[0]))
    }
  }
  pairs.sort((a,b) => b.open.from - a.open.from)
  const markers = Decoration.set(hidden, true)
  return { visible:Decoration.set(ranges, true), hidden:markers, pairs,
    atomic:objects.length ? Decoration.set(hidden.concat(objects), true) : markers }
}

export const live = StateField.define({
  create: decorations,
  update(value, tr) {
    if (tr.docChanged || syntaxTree(tr.startState) !== syntaxTree(tr.state) ||
      tr.effects.some(e => e.is(refresh))) return decorations(tr.state)
    return value
  },
  provide: field => [
    EditorView.decorations.from(field, value => value.visible),
    EditorView.atomicRanges.of(view => view.state.field(field).atomic),
    EditorView.clipboardOutputFilter.of((text, state) => {
      const sel = state.selection.main
      const {from,to} = sel.empty ? state.doc.lineAt(sel.head) : sel
      return text === state.sliceDoc(from,to) ? visibleText(state,from,to) : text
    }),
    EditorState.transactionFilter.of(tr => {
      if (tr.startState.field(field) === plain) return tr
      if (tr.docChanged) return balanceReplacement(tr)
      if (!tr.selection) return tr
      const sel = tr.selection.main
      if (tr.selection.ranges.length !== 1 || sel.from === 0 && sel.to === tr.startState.doc.length && !sel.empty) return tr
      const {from, to} = editableBounds(tr.startState, sel.from, sel.to)
      if (from === sel.from && to === sel.to) return tr
      const selection = sel.anchor <= sel.head ? EditorSelection.single(from,to) : EditorSelection.single(to,from)
      return [tr, { selection, sequential:true }]
    })
  ]
})

// Copy exactly the selected words even when several styles meet inside them.
export function visibleText(state, from, to) {
  const {hidden} = state.field(live)
  let text = '', pos = from
  for (let it = hidden.iter(from); it.value && it.from < to; it.next()) {
    if (it.from > pos) text += state.sliceDoc(pos, it.from)
    pos = Math.max(pos, it.to)
  }
  return text + (pos < to ? state.sliceDoc(pos,to) : '')
}

// Replacing a selection across differently styled runs can remove just one
// side of a pair. Restore the boundary in the same edit (and undo step).
function balanceReplacement(tr) {
  const state = tr.startState, sel = state.selection.main
  if (sel.empty || tr.isUserEvent('input.type.split') ||
      !(tr.isUserEvent('input') || tr.isUserEvent('delete'))) return tr
  const fixes = []
  tr.changes.iterChangedRanges((from,to,start,end) => {
    if (from !== sel.from || to !== sel.to) return
    let close = '', open = ''
    for (const p of state.field(live).pairs) {
      if (p.open.to <= from && from <= p.close.from && p.close.to <= to)
        close += state.sliceDoc(p.close.from, p.close.to)
      if (from <= p.open.from && p.open.to <= to && to <= p.close.from)
        open = state.sliceDoc(p.open.from, p.open.to) + open
    }
    if (close || open) fixes.push({from:end, insert:close + open})
  })
  return fixes.length ? [tr,{changes:fixes, sequential:true}] : tr
}

// Home/End, mouse selection and toolbar commands work in visible text. Leave
// the formatting around that text intact when the user replaces it.
export function editableBounds(state, from, to) {
  const {hidden} = state.field(live)
  if (!hidden.size) return {from, to}
  const collapsed = from === to
  const first = state.doc.lineAt(from), last = state.doc.lineAt(to)
  const marks = []
  hidden.between(first.from, last.to, (start,end,value) => {
    marks.push({start,end,kind:value.spec.kind})
  })
  marks.sort((a,b) => a.start - b.start)
  for (const m of marks) {
    if (m.start <= from && from < m.end && m.kind !== 'close') from = m.end
  }
  if (collapsed && from !== to) return {from, to:from}
  for (const m of marks.reverse()) {
    if (m.start < to && to <= m.end && m.kind === 'close') to = m.start
  }
  return collapsed ? {from:to,to} : {from,to:Math.max(from,to)}
}

// When splitting styled text, close the first line's formatting before Enter
// and reopen it only if there is text left on the second line.
function splitStyled(view) {
  const {state} = view
  const {pairs} = state.field(live)
  let {from,to} = state.selection.main
  const at = pos => pairs.filter(p => p.open.to <= pos && p.close.from >= pos)
  const left = at(from), right = at(to)
  if (!left.length && !right.length) return false
  let close = '', open = ''
  for (const p of left) {
    if (from === p.open.to) from = p.open.from
    else close += state.sliceDoc(p.close.from, p.close.to)
  }
  for (const p of right) {
    if (to === p.close.from) to = p.close.to
    else open = state.sliceDoc(p.open.from, p.open.to) + open
  }
  const insert = close + '\n' + open
  view.dispatch({changes:{from,to,insert},selection:{anchor:from + insert.length},userEvent:'input.type.split',scrollIntoView:true})
  return true
}

// Skip a whole run of adjacent hidden tags, not just the nearest tag. Deleting
// one half of a pair would leave the other half in the saved Markdown.
function moveAcrossMarkup(view, forward, remove, extend = false) {
  const {state} = view, {doc} = state
  const sel = state.selection.main, {hidden} = state.field(live)
  if ((!sel.empty && !extend) || !hidden.size) return false
  let pos = sel.head
  const line = doc.lineAt(pos)
  for (;;) {
    let next = pos
    hidden.between(pos,pos,(a,b) => {
      if (forward ? a === pos : b === pos) next = forward ? b : a
    })
    if (next === pos) break
    pos = next
  }
  if (pos === sel.head) return false
  const edge = pos === (forward ? line.to : line.from)
  if (remove && edge && !forward) {
    const prefix = /^#{1,6}(?:[ \t]+|$)/.exec(line.text)
    if (prefix) {
      view.dispatch({changes:{from:line.from,to:line.from+prefix[0].length},userEvent:'delete.backward'})
      return true
    }
  }
  let target
  if (edge) {
    if (forward ? pos === doc.length : pos === 0) return true
    target = pos + (forward ? 1 : -1)
    if (remove && forward) target += /^#{1,6}(?:[ \t]+|$)/.exec(doc.lineAt(target).text)?.[0].length ?? 0
  } else target = line.from + findClusterBreak(line.text, pos-line.from, forward)
  if (remove) {
    view.dispatch({changes:{from:Math.min(pos,target),to:Math.max(pos,target)},
      userEvent:forward ? 'delete.forward' : 'delete.backward',scrollIntoView:true})
  } else view.dispatch({selection:{anchor:extend ? sel.anchor : target, head:target},scrollIntoView:true})
  return true
}

export const liveKeys = [
  {key:'Enter', run:splitStyled},
  {key:'Shift-ArrowLeft', run:view => moveAcrossMarkup(view, false, false, true)},
  {key:'Shift-ArrowRight', run:view => moveAcrossMarkup(view, true, false, true)},
  ...['ArrowLeft','ArrowRight','Backspace','Delete'].map((key,i) =>
    ({key, run:view => moveAcrossMarkup(view, i % 2 === 1, i >= 2)}))
]
