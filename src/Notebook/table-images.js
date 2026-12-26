// Keep pixels out of CodeMirror's text, history, word count and keystroke messages.
// The short Markdown reference carries the display width, so resizing is undoable.
const reference = /!\[图片\]\(nbimg:([a-f0-9]{32}) "width=(\d{1,4})"\)/g
const png = 'data:image/png;base64,'
const images = new Map()
let saved = new Set()

export const imageSource = (id, width) => `![图片](nbimg:${id} "width=${width}")`
export const imageWidth = width => Math.max(32, Math.min(1600, Math.round(width)))
export const imageURL = id => images.has(id) ? png + images.get(id) : ''

export function loadImages(text, stored = {}, imported = false) {
  images.clear()
  for (const [id, data] of Object.entries(stored)) {
    if (/^[a-f0-9]{32}$/.test(id) && typeof data === 'string') images.set(id, data)
  }
  saved = imported ? new Set() : new Set(images.keys())
  // Re-import self-contained Markdown exported by the native Save As command.
  const ids = referenced(text)
  const known = new Map([...images].map(([id, data]) => [data, id]))
  return text.replace(/!\[图片\]\(data:image\/png;base64,([a-zA-Z0-9+/]+=*) "width=(\d{1,4})"\)/g,
    (_, data, width) => {
      const id = known.get(data) ?? storeImage(ids, data)
      ids.add(id)
      known.set(data, id)
      return imageSource(id, imageWidth(+width))
    })
}

function referenced(text) {
  const ids = new Set()
  for (const match of text.matchAll(/nbimg:([a-f0-9]{32})/g))
    if (images.has(match[1])) ids.add(match[1])
  return ids
}

export function imageChanges(text) {
  if (!images.size && !saved.size) return
  const ids = referenced(text)
  if (ids.size === saved.size && [...saved].every(id => ids.has(id))) return
  saved = ids
  return Object.fromEntries([...ids].map(id => [id, images.get(id)]))
}

export function addImage(text, data) {
  return storeImage(referenced(text), data)
}

function storeImage(ids, data) {
  let total = data.length
  for (const id of ids) total += images.get(id).length
  if (ids.size >= 32 || total > 16 * 1024 * 1024 || data.length > 4 * 1024 * 1024)
    throw Error('表格中的图片已达到存储上限，请缩小图片后重试。')
  const id = crypto.randomUUID().replaceAll('-', '')
  images.set(id, data)
  return id
}

export async function clipboardImage(file) {
  if (file.size > 28 * 1024 * 1024) throw Error('图片文件太大。')
  const bitmap = await createImageBitmap(file)
  try {
    const canvas = document.createElement('canvas')
    const longest = Math.max(bitmap.width, bitmap.height)
    if (longest > 12000 || bitmap.width * bitmap.height > 36000000) throw Error('图片的像素尺寸太大。')
    for (const limit of [1600, 1200, 960]) {
      const scale = Math.min(1, limit / longest)
      canvas.width = Math.max(1, Math.round(bitmap.width * scale))
      canvas.height = Math.max(1, Math.round(bitmap.height * scale))
      canvas.getContext('2d').drawImage(bitmap, 0, 0, canvas.width, canvas.height)
      const url = canvas.toDataURL('image/png')
      if (url.startsWith(png) && url.length - png.length <= 4 * 1024 * 1024) return url.slice(png.length)
    }
    throw Error('图片文件太大。')
  } finally { bitmap.close() }
}

// In an editable cell each picture is one indivisible item, with ordinary
// editable text on either side. Never expose a base64 string to the caret.
function picture(img, id, width) {
  const frame = document.createElement('span')
  frame.className = 'cell-picture'
  frame.contentEditable = 'false'
  frame.dataset.source = imageSource(id, width)
  frame.dataset.id = id
  frame.style.width = width + 'px'
  img.draggable = false
  img.removeAttribute('width')
  frame.append(img)
  for (const [name, label] of [['resize', '拖动调整图片大小'], ['remove', '删除图片']]) {
    const button = document.createElement('button')
    button.type = 'button'
    button.tabIndex = -1
    button.className = 'cell-' + name
    button.title = label
    button.setAttribute('aria-label', label)
    frame.append(button)
  }
  return frame
}

export function fillCell(td, text, editing, html) {
  if (!editing) {
    td.innerHTML = html
    for (const img of td.querySelectorAll('img[data-nb-image]')) {
      const holder = document.createElement('span')
      img.replaceWith(holder)
      holder.replaceWith(picture(img, img.dataset.nbImage, img.width))
    }
    return
  }
  td.replaceChildren()
  let start = 0
  for (const match of text.matchAll(reference)) {
    const src = imageURL(match[1])
    if (!src) continue
    const img = new Image()
    img.alt = '图片'
    img.src = src
    td.append(text.slice(start, match.index), picture(img, match[1], +match[2]))
    start = match.index + match[0].length
  }
  td.append(text.slice(start))
}

export function cellText(node) {
  if (node.nodeType === Node.TEXT_NODE) return node.nodeValue
  if (node.classList?.contains('cell-picture')) return node.dataset.source
  let text = ''
  for (const child of node.childNodes) text += cellText(child)
  return text
}
