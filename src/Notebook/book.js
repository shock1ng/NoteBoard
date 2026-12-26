import './book.css'
import { Compartment, EditorState, Transaction } from '@codemirror/state'
import { EditorView, keymap } from '@codemirror/view'
import { defaultKeymap, history, historyKeymap, undoDepth, redoDepth, indentWithTab } from '@codemirror/commands'
import { search, searchKeymap } from '@codemirror/search'
import { markdown, markdownKeymap } from '@codemirror/lang-markdown'
import { GFM } from '@lezer/markdown'
import { refresh, editMode, live, liveKeys, visibleText, tableContext } from './live.js'
import { run, onHeading } from './commands.js'
import { headings, fromHTML, render, diagrams } from './markdown.js'
import { addImage, clipboardImage, imageChanges, loadImages, sharpen } from './table-images.js'

const $ = s => document.querySelector(s)
const bar = $('#bar'), scroll = $('#scroll'), paper = $('#paper'), page = $('#ruled')
const preview = $('#preview'), editor = $('#editor'), title = $('#title'), mode = $('#mode')
const root = document.documentElement
const rowHeight = () => parseFloat(getComputedStyle(root).getPropertyValue('--row')) || 40
const channel = window.chrome?.webview
const send = (type, data = {}) => channel?.postMessage({ type, ...data })
const styles = document.createElement('style')
const wrapping = new Compartment()
const wrapMode = () => settings.wrap === false ? [] : EditorView.lineWrapping
document.head.append(styles)
let view, zoom = 1, css = '', wordCount = '', contentWidth = 0, contentBottom = 0, frame = 0
let settings = {}, initialized = false, nativeContextMenu = false, blank = null, recountTimer
const source = () => blank === null ? view.state.doc.toString() : view.state.sliceDoc(0, blank)
function layout() {
  if (!view || frame) return
  frame = requestAnimationFrame(() => {
    frame = 0
    const bodyHeight = (mode.value === 'preview' ? preview : editor).offsetHeight
    send('layout', { x: scroll.scrollLeft, y: scroll.scrollTop, width: scroll.scrollWidth / zoom,
      height: scroll.scrollHeight / zoom, bottom: 128 + bodyHeight, zoom })
  })
}
scroll.addEventListener('scroll', layout)
for (const event of ['load', 'error']) paper.addEventListener(event, ({target}) => {
  if (target.matches('img[data-nb-image]')) sharpen(target)
}, true)
const obs = new ResizeObserver(layout)
for (const node of [scroll, paper, editor, preview]) obs.observe(node)

function changed(edited = false) {
  if (!initialized) return
  if (edited === true) { blank = null; lastPress = null }
  const text = source()
  const style = { ...settings, css }
  const images = imageChanges(text)
  if (images) style.tableImages = images
  send('changed', { text, settings:style, title: title.value,
    undo: undoDepth(view.state) > 0, redo: redoDepth(view.state) > 0 })
  clearTimeout(recountTimer)
  if (view.state.doc.length < 30000) stats(true)
  else recountTimer = setTimeout(() => stats(true), 180)
}
function stats(recount) {
  const { doc, selection } = view.state
  if (recount) {
    const text = visibleText(view.state,0,blank ?? doc.length).replace(/!\[图片\]\(nbimg:[a-f0-9]{32} "width=\d+"\)/g, '')
    const word = /[\p{Script=Han}\p{Script=Hiragana}\p{Script=Katakana}]|(?:(?![\p{Script=Han}\p{Script=Hiragana}\p{Script=Katakana}])[\p{L}\p{N}])+/gu
    let count = 0
    while (word.test(text)) count++
    wordCount = `${count} 字  ·  ${text.length} 字符`
  }
  const pos = selection.main.head, line = doc.lineAt(pos)
  const text = `${wordCount}  ·  ${line.number} 行 ${visibleText(view.state,line.from,pos).length+1} 列` +
    (selection.main.empty ? '' : `  ·  选中 ${visibleText(view.state,selection.main.from,selection.main.to).length}`)
  send('stats', { text })
}
function createView(text) {
  const keys = { 'Mod-b':'bold','Mod-i':'italic','Mod-u':'underline','Mod-k':'link','Mod-h':'replace',
    'F3':'next','Shift-F3':'previous','Mod-f':'find','Mod-g':'goto','F5':'date' }
  const commands = Object.entries(keys).map(([key,action]) => ({ key, run: v => { run(v, action); return true } }))
  view = new EditorView({
    parent: editor,
    doc: text,
    dispatchTransactions(transactions, current) {
      // Uncommitted rows must undo with the first character, not survive it.
      if (!temporary && blank !== null && transactions.length === 1 && transactions[0].docChanged) {
        const tr = transactions[0]
        const from = blank
        if (tr.newDoc.length >= from && tr.newDoc.slice(0, from).eq(current.state.doc.slice(0, from))) {
          const reset = current.state.update({ changes: { from, to:current.state.doc.length },
            annotations:Transaction.addToHistory.of(false) })
          const edited = reset.state.update({changes:{from,insert:tr.newDoc.slice(from)},
            selection:tr.newSelection, userEvent:tr.annotation(Transaction.userEvent), scrollIntoView:tr.scrollIntoView})
          blank = null
          return current.update([reset, edited])
        }
      }
      current.update(transactions)
    },
    extensions: [
      EditorState.phrases.of({ 'Find': '查找', 'Replace': '替换', 'next':'下一个', 'previous':'上一个', 'prev':'上一个',
        'Go to line':'转到行', 'go':'跳转', 'by word':'全字匹配',
        'all':'全选', 'match case':'区分大小写', 'regexp':'正则', 'replace':'替换', 'replace all':'全部替换',
        'close':'关闭', 'current match':'当前匹配', 'replaced $ matches':'已替换 $ 处' }),
      EditorView.contentAttributes.of({ 'aria-label': '横线正文', spellcheck: 'false' }),
      history(), markdown({ extensions:[GFM], addKeymap:false }), editMode, live, search({ top:true }),
      wrapping.of(wrapMode()), keymap.of([...commands, ...liveKeys,
        ...markdownKeymap.map(binding => ({ ...binding, run: v => !settings.plain && binding.run(v) })),
        ...historyKeymap, ...searchKeymap, ...defaultKeymap, indentWithTab]),
      EditorView.updateListener.of(update => {
        if (update.docChanged && !temporary) changed(true)
        else if (update.selectionSet) stats(false)
        if (update.docChanged || update.selectionSet) {
          requestAnimationFrame(() => {
            if (!view.hasFocus) return
            const caret = view.coordsAtPos(view.state.selection.main.head)
            if (!caret) return
            const bounds = scroll.getBoundingClientRect()
            if (caret.bottom > bounds.bottom - 6) scroll.scrollTop += caret.bottom - bounds.bottom + 12
            if (caret.top < bounds.top) scroll.scrollTop += caret.top - bounds.top - 10
          })
        }
      })
    ]
  })
  // Resolve the initial caret after the live formatting ranges are available.
  if (!settings.plain) view.dispatch({selection:view.state.selection})
  stats(true)
}

// A single click below the last line gets a caret immediately. The gap is
// committed only on input; a double click must not add rows or an undo step.
let temporary = false, lastPress = null
function gap(from, count) {
  temporary = true
  try {
    view.dispatch({ changes:{ from, to:view.state.doc.length, insert:'\n'.repeat(count) },
      selection:{ anchor:from + count }, annotations:Transaction.addToHistory.of(false) })
  } finally { temporary = false }
  blank = count ? from : null
}
function clearGap() { if (blank !== null) gap(blank, 0) }
function placeCaret(event, rect, preserveSelection = false) {
  const extra = Math.floor((event.clientY - rect.bottom) / (zoom * rowHeight())) + 1
  if (extra > 0) gap(view.state.doc.length, extra)
  else {
    const pos = view.posAtCoords({ x: Math.min(rect.right-1, Math.max(rect.left+1,event.clientX)), y:event.clientY }, false)
      ?? view.state.doc.length
    const { from, to } = view.state.selection.main
    let inside = preserveSelection && from < to && pos >= from && pos <= to
    if (inside && (pos === from || pos === to)) {
      // posAtCoords also snaps blank space after a line to its last offset.
      // Only keep a boundary selection when the click hits the selected glyph.
      const edge = view.coordsForChar(pos === from ? from : to - 1)
      if (edge) inside = event.clientX >= edge.left && event.clientX <= edge.right
    }
    if (!inside) view.dispatch({ selection:{ anchor:pos } })
  }
  view.focus()
}
page.addEventListener('mousedown', event => {
  if (event.target.closest('.live-table')) { lastPress = null; clearGap(); return }
  tableContext.set(null)
  if (mode.value === 'preview' || event.button || event.target.closest('button,a,input')) return
  // The first click can create a new .cm-line under the pointer, so the
  // browser's dblclick (which requires the same target) is not reliable.
  const rectPaper = paper.getBoundingClientRect()
  const x = (event.clientX - rectPaper.left)/zoom, y = (event.clientY - rectPaper.top)/zoom
  if (lastPress && (event.detail === 2 || event.timeStamp-lastPress.time < 420) &&
      Math.hypot(lastPress.x-x, lastPress.y-y)*zoom < 5) {
    lastPress = null
    event.preventDefault()
    event.stopPropagation()
    clearGap()
    view.contentDOM.blur()
    send('box', { x, y })
    return
  }
  lastPress = { x, y, time:event.timeStamp }
  if (blank !== null) clearGap()
  const rect = editor.getBoundingClientRect()
  if (event.clientY >= rect.bottom || event.target === page) {
    event.preventDefault()
    placeCaret(event, rect)
  }
}, true)
title.onfocus = () => { tableContext.set(null); clearGap() }
title.oninput = () => changed()
title.onblur = () => send('title', { title:title.value })
title.onkeydown = e => { if (e.key === 'Enter') focusEditor() }
function focusEditor() {
  if (mode.value === 'preview') switchMode('live')
  view.focus()
}
function switchMode(value) {
  tableContext.set(null)
  clearGap()
  mode.value = value
  const read = value === 'preview'
  view.dispatch({ effects:refresh.of(value) })
  if (value === 'live') view.dispatch({selection:view.state.selection})
  stats(true)
  preview.hidden = !read
  editor.hidden = read
  if (read) {
    preview.innerHTML = render(source())
    diagrams(preview)
  } else view.requestMeasure()
  layout()
}
mode.onchange = () => {
  switchMode(mode.value)
  if (settings.plain && mode.value !== 'source') {
    settings.plain = false
    changed()
  }
}
preview.addEventListener('change', e => {
  if (!e.target.matches('input[data-line]')) return
  const line = view.state.doc.line(Number(e.target.dataset.line) + 1)
  const index = line.text.search(/\[[ xX]\]/)
  if (index < 0) return
  const pos = line.from + index + 1
  view.dispatch({ changes:{ from:pos, to:pos+1, insert:e.target.checked ? 'x' : ' ' } })
})
document.addEventListener('click', e => {
  const anchor = e.target.closest('a')
  if (!anchor) return
  e.preventDefault()
  if (anchor.hash && anchor.getAttribute('href').startsWith('#')) document.getElementById(anchor.hash.slice(1))?.scrollIntoView()
  else if (/^https?:$/.test(anchor.protocol)) send('link', { url:anchor.href })
})
function outline() {
  const panel = $('#outline')
  panel.replaceChildren()
  for (const heading of headings(source())) {
    const b = document.createElement('button')
    b.textContent = heading.title
    b.style.paddingLeft = `${8+12*(heading.level-1)}px`
    b.onclick = () => {
      panel.hidden = true
      focusEditor()
      const pos = view.state.doc.line(heading.line).from
      view.dispatch({ selection:{ anchor:pos }, effects:EditorView.scrollIntoView(pos,{y:'start'}) })
    }
    panel.append(b)
  }
  if (!panel.children.length) panel.textContent = '添加标题后，这里会显示大纲。'
}

function theme(value) {
  css = value
  const scoped = new CSSStyleSheet()
  scoped.replaceSync(value.replace(/@import[^;]*;|url\s*\([^)]*\)/gi, ''))
  styles.textContent = [...scoped.cssRules].filter(r => r.type === CSSRule.STYLE_RULE)
    .map(rule => `.prose :is(${rule.selectorText}){${rule.style.cssText}}`).join('\n')
}
function appearance(data) {
  for (const [key, value] of Object.entries(data)) root.style.setProperty('--' + key, value)
}
function typography() {
  $('#font').value = settings.font
  $('#size').value = settings.size
  appearance({ face:settings.font, size:settings.size + 'px', row:settings.size > 30 ? '80px' : '40px' })
  view?.dispatch({ effects:refresh.of(mode.value) })
  view?.requestMeasure()
}
for (const size of [12,14,16,18,20,22,24,26,28,30,32,36,40,48]) $('#size').add(new Option(size,size))
for (const id of ['font','size','heading','color']) {
  $('#'+id).onchange = event => {
    const value = event.target.value
    focusEditor()
    if ((id === 'font' || id === 'size') && view.state.selection.main.empty && !onHeading(view.state)) {
      settings[id] = id === 'size' ? Number(value) : value
      typography()
      changed()
    } else {
      run(view,id,value)
      if (id === 'heading') event.target.value = ''
      if (id === 'color') $('#colorLabel').style.textDecorationColor = value
      typography()
    }
  }
}
function command(action,value) {
  if (action === 'leaveTable') return tableContext.set(null)
  if (action === 'chooseImage') return send('chooseImage', tableContext.widget ? {table:true} : {})
  if (action === 'tableImage') {
    const widget = tableContext.widget
    if (!widget) throw Error('请先选择要插入图片的单元格。')
    widget.insertImage(view, addImage(value))
    return
  }
  if (action === 'paste' && tableContext.widget && value) return tableContext.widget.insert(view, value)
  if (['rowAbove','rowBelow','rowDelete','colLeft','colRight','colDelete'].includes(action)) {
    const { widget, r, c } = tableContext
    tableContext.set(null)
    if (widget) widget.tableCommand(view, action, r, c)
    return
  }
  if (['save','saveAs','open','new','quick','global','full','escape'].includes(action)) return send('command',{ action })
  if (['larger','smaller','resetZoom'].includes(action)) {
    zoomAt(action === 'resetZoom' ? 1 : zoom + (action === 'larger' ? .1 : -.1), scroll.clientHeight/2)
    return
  }
  if (action === 'wrap') {
    settings.wrap = settings.wrap === false
    view.dispatch({effects:wrapping.reconfigure(wrapMode())})
    $('[data-action=wrap]').setAttribute('aria-checked',settings.wrap)
    changed()
    return
  }
  if (action === 'ruled') {
    settings.ruled = settings.ruled === false
    page.classList.toggle('unruled', settings.ruled === false)
    $('#insert [data-action=ruled]').setAttribute('aria-checked', String(settings.ruled !== false))
    changed()
    return
  }
  if (action === 'theme') {
    $('#theme textarea').value = css
    $('#theme').showModal()
    return
  }
  focusEditor()
  if (action === 'cut') {
    // The host confirms only after writing to the clipboard. The editor
    // selection may have changed while the flyout was open.
    const { from, to } = view.state.selection.main
    if (from < to && visibleText(view.state, from, to) === value)
      view.dispatch({ ...view.state.replaceSelection(''), userEvent: 'delete.cut' })
    return
  }
  if (action === 'paste') {
    if (typeof value !== 'string' || !value) return
    if (value.includes('\r\n')) settings.crlf = true
    view.dispatch({ ...view.state.replaceSelection(value), userEvent: 'input.paste' })
    return
  }
  run(view,action,value)
}
$('#theme').onclose = () => {
  if ($('#theme').returnValue === 'apply') {
    theme($('#theme textarea').value)
    changed()
  }
}

// Shared popup-menu machinery for the right-click menu and the toolbar's
// formula menu: grouped items, keyboard navigation, viewport clamping. Every
// item reuses the same command() channel. Items already on the toolbar or in
// the "more" panel are deliberately absent here.
const menus = []
const menuGroups = [
  { label: '插入', items: [
    { action: 'chooseImage', label: '插入图片…' },
    { action: 'link', label: '链接', key: 'Ctrl+K' },
    { action: 'footnote', label: '脚注' },
    { action: 'rule', label: '分隔线' },
    { action: 'date', label: '日期和时间', key: 'F5' }
  ]},
  { label: '代码与公式', items: [
    { action: 'diagram', label: 'Mermaid 图表' }
  ]},
  { label: '文字样式', items: [
    { action: 'sup', label: '上标' },
    { action: 'sub', label: '下标' }
  ]},
  { label: '文档', items: [
    { action: 'toc', label: '文档目录' },
    { action: 'goto', label: '转到行…', key: 'Ctrl+G' },
    { action: 'find', label: '查找和替换', key: 'Ctrl+F' }
  ]}
]
const mathGroup = { label: '代码与公式', items: [
  { action: 'code', label: '行内代码' },
  { action: 'fence', label: '代码块' },
  { action: 'math', label: '行内公式' },
  { action: 'equation', label: '独立公式' }
]}
const tableGroup = { label: '表格', items: [
  { action: 'rowAbove', label: '在上方插入行' },
  { action: 'rowBelow', label: '在下方插入行' },
  { action: 'rowDelete', label: '删除行' },
  { action: 'colLeft', label: '在左侧插入列' },
  { action: 'colRight', label: '在右侧插入列' },
  { action: 'colDelete', label: '删除列' }
]}
function makeMenu(el, getGroups, trigger) {
  const menu = { el, index: -1 }
  menu.items = () => [...el.querySelectorAll('[role=menuitem],[role=menuitemcheckbox]')].filter(b => !b.disabled)
  menu.build = () => {
    el.replaceChildren()
    for (const group of getGroups()) {
      if (!group.items.length) continue
      const section = document.createElement('div')
      section.className = 'menu-group'
      section.setAttribute('role', 'group')
      const heading = document.createElement('div')
      heading.className = 'menu-label'
      heading.textContent = group.label
      heading.id = el.id + '-label-' + group.label
      section.setAttribute('aria-labelledby', heading.id)
      section.append(heading)
      for (const item of group.items) {
        const button = document.createElement('button')
        button.type = 'button'
        button.dataset.action = item.action
        button.setAttribute('role', item.check ? 'menuitemcheckbox' : 'menuitem')
        button.tabIndex = -1
        if (group === tableGroup && item.action === 'rowDelete' && tableContext.r === 0) {
          button.disabled = true
          button.setAttribute('aria-disabled', 'true')
        }
        const name = document.createElement('span')
        name.textContent = item.label
        button.append(name)
        if (item.key) {
          const hint = document.createElement('span')
          hint.className = 'menu-key'
          hint.textContent = item.key
          button.append(hint)
        }
        if (item.check) button.setAttribute('aria-checked', String(settings.wrap !== false))
        section.append(button)
      }
      el.append(section)
    }
  }
  menu.close = () => {
    el.hidden = true
    menu.index = -1
    trigger?.setAttribute('aria-expanded', 'false')
  }
  menu.open = (x, y) => {
    for (const other of menus) if (other !== menu) other.close()
    menu.build()
    el.hidden = false
    el.style.left = '0px'
    el.style.top = '0px'
    const rect = el.getBoundingClientRect()
    el.style.left = Math.max(4, Math.min(x, innerWidth - rect.width - 6)) + 'px'
    el.style.top = Math.max(4, Math.min(y, innerHeight - rect.height - 6)) + 'px'
    // Open without highlighting any item; the first arrow/Tab enters navigation.
    menu.index = -1
    el.focus({ preventScroll: true })
    trigger?.setAttribute('aria-expanded', 'true')
  }
  menu.move = delta => {
    const items = menu.items()
    if (!items.length) return
    if (menu.index < 0) menu.index = delta > 0 ? 0 : items.length - 1
    else menu.index = (menu.index + delta + items.length) % items.length
    items[menu.index].focus()
  }
  el.addEventListener('click', e => {
    const button = e.target.closest('button[data-action]')
    if (!button) return
    // The document-level click handler also dispatches data-action buttons; stop
    // it here so the command runs exactly once.
    e.stopPropagation()
    const action = button.dataset.action
    menu.close()
    command(action)
  })
  el.addEventListener('keydown', e => {
    const key = e.key
    if (key === 'ArrowDown') { e.preventDefault(); menu.move(1) }
    else if (key === 'ArrowUp') { e.preventDefault(); menu.move(-1) }
    else if (key === 'Home') { e.preventDefault(); menu.index = 0; menu.items()[0]?.focus() }
    else if (key === 'End') { e.preventDefault(); const items = menu.items(); menu.index = items.length - 1; items.at(-1)?.focus() }
    else if (key === 'Escape') { e.preventDefault(); menu.close(); view.focus() }
    else if (key === 'Tab') { e.preventDefault(); menu.move(e.shiftKey ? -1 : 1) }
    else if (key === 'Enter' || key === ' ') {
      const button = e.target.closest('button[data-action]')
      if (button && !button.disabled && menu.index >= 0) { e.preventDefault(); button.click() }
    }
  })
  menus.push(menu)
  return menu
}
const contextMenu = makeMenu($('#context'), () => tableContext.widget ? [tableGroup, ...menuGroups] : menuGroups)
const mathMenu = makeMenu($('#mathmenu'), () => [mathGroup], $('[data-panel=mathmenu]'))
page.addEventListener('contextmenu', e => {
  if (mode.value === 'preview') return
  if (e.target.closest('input,select,textarea,button,a')) return
  if (nativeContextMenu && e.target.closest('.live-code')) return
  e.preventDefault()
  if (!e.target.closest('.live-table')) tableContext.set(null)
  for (const p of document.querySelectorAll('.panel')) if (!menus.some(m => m.el === p)) p.hidden = true
  if (nativeContextMenu) {
    // The XAML flyout sits above both the WebView and the drawing layer.
    for (const menu of menus) menu.close()
    lastPress = null
    let selection = ''
    if (!tableContext.widget) {
      clearGap()
      placeCaret(e, editor.getBoundingClientRect(), true)
      const { from, to } = view.state.selection.main
      selection = visibleText(view.state, from, to)
    }
    send('contextMenu', { x:e.clientX, y:e.clientY, selection, tableRow:tableContext.widget ? tableContext.r : -1 })
    return
  }
  contextMenu.open(e.clientX, e.clientY)
})
document.addEventListener('mousedown', e => {
  for (const menu of menus) {
    if (menu.el.hidden || menu.el.contains(e.target)) continue
    // Clicking the formula button toggles its menu via the click handler.
    if (menu.el.id === 'mathmenu' && e.target.closest('[data-panel=mathmenu]')) continue
    menu.close()
  }
})
window.addEventListener('blur', () => menus.forEach(m => m.close()))
scroll.addEventListener('scroll', () => menus.forEach(m => m.close()))

document.addEventListener('mousedown', e => {
  if (!e.target.closest('.panel,[data-panel]')) for (const p of document.querySelectorAll('.panel')) p.hidden = true
  if (e.target.closest('nav button')) e.preventDefault()
})
document.addEventListener('click', e => {
  const button = e.target.closest('button')
  if (button?.dataset.panel) {
    const panel = $('#'+button.dataset.panel)
    if (panel.id === 'mathmenu') {
      e.stopPropagation()
      if (!panel.hidden) mathMenu.close()
      else {
        for (const p of document.querySelectorAll('.panel')) if (p !== panel) p.hidden = true
        const r = button.getBoundingClientRect()
        mathMenu.open(r.left, r.bottom + 4)
      }
      return
    }
    for (const node of document.querySelectorAll('.panel')) if (node !== panel) node.hidden = true
    for (const m of menus) m.close()
    if (panel.id === 'outline') outline()
    panel.hidden = !panel.hidden
    if (panel.id === 'insert') panel.style.left = Math.max(4, Math.min(innerWidth-panel.offsetWidth-10,button.getBoundingClientRect().left))+'px'
  }
  if (button?.dataset.action) {
    $('#insert').hidden = true
    command(button.dataset.action)
  }
})
document.addEventListener('keydown', e => {
  const key = e.key.toLowerCase()
  if (blank !== null && (/^(arrow|home|end|page|escape|backspace|delete)/.test(key) ||
      e.ctrlKey && ['a','z','y','f','h','x','c'].includes(key))) clearGap()
  const action = e.ctrlKey ? { s:e.shiftKey ? 'saveAs':'save', o:'open', n:'new', p:'quick', f:e.shiftKey?'global':null,
    '+':'larger', '=':'larger','-':'smaller','0':'resetZoom' }[key] :
    (key === 'f11' ? 'full' : null)
  if (action) {
    e.preventDefault()
    e.stopPropagation()
    command(action)
  }
  if (key === 'escape') {
    for (const m of menus) m.close()
    for (const p of document.querySelectorAll('.panel')) p.hidden = true
  }
}, true)
document.addEventListener('paste', e => {
  const td = e.target.closest('.live-table :is(td,th)')
  if (td) {
    e.preventDefault()
    e.stopPropagation()
    const widget = td.closest('.live-table').__widget
    tableContext.set(td, widget.caretOffset(td, true))
    const file = [...e.clipboardData.files].find(f => f.type.startsWith('image/'))
    const text = e.clipboardData.getData('text/plain')
    if (file && nativeContextMenu) send('image', {table:true})
    else if (file) {
      clipboardImage(file).then(data => {
        if (td.isConnected && td.closest('.live-table') === tableContext.dom &&
            +td.dataset.r === tableContext.r && +td.dataset.c === tableContext.c)
          command('tableImage', data)
      }).catch(error => send('error', {task:'paste', error:error.message}))
    } else if (text) widget.insert(view, text)
    else send('image', {table:true})
    return
  }
  if (e.clipboardData.files.length && e.clipboardData.files[0].type.startsWith('image/')) {
    e.preventDefault()
    const rect = paper.getBoundingClientRect()
    const at = view.coordsAtPos(view.state.selection.main.head)
    send('image', {x: at ? (at.left-rect.left)/zoom : 76, y:at ? (at.top-rect.top)/zoom : 128})
    clearGap()
  } else if (editor.contains(e.target) && e.clipboardData.getData('text/plain').includes('\r\n')) settings.crlf = true
}, true)
function geometry(data) {
  const previous = zoom
  zoom = data.zoom || 1
  appearance({ zoom })
  if (data.cornerInset != null) scroll.style.setProperty('--corner-inset', data.cornerInset + 'px')
  contentWidth = data.right
  contentBottom = data.bottom
  paper.style.minWidth = contentWidth + 'px'
  page.style.setProperty('--content-bottom', contentBottom + 'px')
  editor.style.maxWidth = preview.style.maxWidth = Math.max(80, scroll.clientWidth/zoom - 102) + 'px'
  if (data.x != null) scroll.scrollTo(data.x, data.y)
  if (zoom > previous) paper.querySelectorAll('img[data-nb-image]').forEach(sharpen)
  layout()
}
window.addEventListener('resize', () => geometry({zoom, right:contentWidth, bottom:contentBottom}))
scroll.addEventListener('wheel', e => {
  if (!e.ctrlKey) return
  e.preventDefault()
  zoomAt(zoom * Math.exp(-e.deltaY/560), e.clientY-44)
}, { passive:false })
function zoomAt(value, y) {
  const next = Math.min(3.2,Math.max(.55,value))
  geometry({ zoom:next, right:contentWidth, bottom:contentBottom, x:scroll.scrollLeft*next/zoom,
    y:(scroll.scrollTop+y)*next/zoom-y })
}

function load(data) {
  initialized = false
  tableContext.set(null)
  nativeContextMenu = data.nativeContextMenu === true
  view?.destroy()
  view = null
  mode.value = 'live'
  editor.hidden = false
  preview.hidden = true
  preview.replaceChildren()
  blank = null
  lastPress = null
  const imported = data.html != null ? fromHTML(data.html) : null
  const original = imported ? imported.text : data.text
  const raw = loadImages(original, imported?.tableImages ?? data.settings?.tableImages, !!imported)
  title.value = data.title
  $('time').textContent = data.date
  settings = {font:'微软雅黑', size:20, ...data.settings}
  delete settings.tableImages
  $('[data-action=wrap]').setAttribute('aria-checked',settings.wrap !== false)
  if (settings.ruled == null) settings.ruled = true
  page.classList.toggle('unruled', settings.ruled === false)
  $('#insert [data-action=ruled]').setAttribute('aria-checked', String(settings.ruled !== false))
  theme(settings.css || '')
  appearance(data.colors)
  typography()
  createView(raw)
  geometry(data)
  if (data.plain || settings.plain) {
    settings.plain = true
    switchMode('source')
  }
  initialized = true
  if (imported?.layer) send('layer',{layer:imported.layer})
  if (imported || raw !== original) changed()
  send('ready')
  requestAnimationFrame(() => scroll.scrollTo(data.x, data.y))
}

async function receive({data}) {
  try {
    switch (data.type) {
      case 'init': load(data); break
      case 'layout': geometry(data); break
      case 'colors': appearance(data.colors); break
      case 'title': title.value = data.title; break
      case 'command': command(data.action, data.value); break
      case 'flush': send('flushed', { id:data.id }); break
      case 'export': {
        clearGap()
        const { save } = await import('./export.js')
        await save({ ...data, source:source(), settings, send, title:title.value })
        break
      }
    }
  } catch (e) {
    send('error', { error: String(e.message), task:data.type })
  }
}
if (channel) {
  channel.addEventListener('message', receive)
  send('init')
} else load({ title:'',text:'',date:'',colors:{},bottom:0,right:0,x:0,y:0 })

const originalTools = [...bar.children]
function fitBar() {
  const more = $('#insert')
  for (const el of originalTools) {
    bar.append(el)
    if(el.dataset.label) el.innerHTML = el.dataset.label
  }
  for (const key of ['link','quote','number','bullet','math','strike','mark','task','color','underline','italic','font','table','find','size','bold','heading']) {
    if (bar.scrollWidth <= bar.clientWidth) break
    const el = bar.querySelector('[data-action="'+key+'"]') ||
      (key === 'math' ? bar.querySelector('[data-panel=mathmenu]') : null) ||
      $('#'+(key==='color'?'colorLabel':key))
    if (!el) continue
    if (el.tagName==='BUTTON' && el.title) {
      el.dataset.label ||= el.innerHTML
      el.textContent = el.title.split(' ')[0]
    }
    more.append(el)
  }
}
new ResizeObserver(fitBar).observe(bar)
