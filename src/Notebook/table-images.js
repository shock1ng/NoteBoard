// Keep pixels out of CodeMirror's text, history, word count and keystroke messages.
// The short Markdown reference carries the display width, so resizing is undoable.
const reference = /!\[图片\]\(nbimg:([a-f0-9]{32}) "width=(\d{1,4})"\)/g
const asset = /^nbasset:([a-f0-9]{64}\.(?:png|jpg))$/
export const imageOrigin = 'https://images.noteboard.local'
const maxBytes = 12 * 1024 * 1024
const images = new Map()
let saved = new Set()

export const imageSource = (id, width) => `![图片](nbimg:${id} "width=${width}")`
export const imageWidth = width => Math.max(32, Math.min(1600, Math.round(width)))
export const imageData = id => images.get(id)
export const fileURL = data => {
  const match = asset.exec(data)
  return match ? `${imageOrigin}/${match[1]}` : ''
}
export const dataURL = data => 'data:image/' + (data.startsWith('/9j/') ? 'jpeg' : 'png') + ';base64,' + data
export function isEmbedded(data) {
  return typeof data === 'string' && data.length <= maxBytes * 4 / 3 && data.length % 4 === 0 &&
    (data.startsWith('iVBORw0KGgo') || data.startsWith('/9j/')) && /^[a-zA-Z0-9+/]+={0,2}$/.test(data)
}
export function imageURL(id) {
  const data = images.get(id)
  if (!data) return ''
  const url = fileURL(data)
  return url ? url + '?preview=1' : dataURL(data)
}

// Long screenshots can need the original even at a modest display width.
// Measure after the thumbnail loads, and again when the notebook zoom changes.
export function sharpen(img) {
  if (!img.complete || !img.src.endsWith('?preview=1')) return
  const original = fileURL(images.get(img.dataset.nbImage))
  if (!original) return
  const rect = img.getBoundingClientRect()
  if (!img.naturalWidth || Math.max(rect.width, rect.height) * devicePixelRatio > 640) img.src = original
}

export function loadImages(text, stored = {}, imported = false) {
  images.clear()
  for (const [id, data] of Object.entries(stored)) {
    if (!/^[a-f0-9]{32}$/.test(id)) continue
    if (!isEmbedded(data) && (imported || typeof data !== 'string' || !fileURL(data)))
      throw Error('笔记中的图片数据无效。')
    images.set(id, data)
  }
  saved = imported ? new Set() : new Set(images.keys())
  // Re-import self-contained Markdown exported by the native Save As command.
  const known = new Map([...images].map(([id, data]) => [data, id]))
  return text.replace(/!\[图片\]\(data:image\/(?:png|jpeg);base64,([a-zA-Z0-9+/]+={0,2}) "width=(\d{1,4})"\)/g,
    (_, data, width) => {
      const id = known.get(data) ?? addImage(data)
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

export function addImage(data) {
  if (typeof data !== 'string' || (!fileURL(data) && !isEmbedded(data))) throw Error('无法读取图片。')
  const id = crypto.randomUUID().replaceAll('-', '')
  images.set(id, data)
  return id
}

// Standalone editor fallback. In NoteBoard, clipboard and file-picker images
// share the native decoder and only a short resource key crosses into the page.
export async function clipboardImage(file) {
  if (!file.size || file.size > 256 * 1024 * 1024) throw Error('请选择不超过 256 MiB 的有效图片。')
  const url = URL.createObjectURL(file)
  const probe = new Image()
  try {
    await new Promise((resolve, reject) => {
      probe.onload = resolve
      probe.onerror = () => reject(Error('无法读取图片。'))
      probe.src = url
    })
  } finally { URL.revokeObjectURL(url) }
  const w = probe.naturalWidth, h = probe.naturalHeight
  const longest = Math.max(w, h)
  if (!w || !h || longest > 32768 || w * h > 100000000) throw Error('图片的像素尺寸太大。')
  const edge = longest >= 4 * Math.min(w,h) ? 16384 : 4096
  const scale = Math.min(1, edge / longest, Math.sqrt(16777216 / (w * h)))
  const bitmap = await createImageBitmap(file, {
    resizeWidth: Math.max(1, Math.floor(w * scale)), resizeHeight: Math.max(1, Math.floor(h * scale)),
    resizeQuality: 'high'
  })
  try {
    const canvas = document.createElement('canvas')
    const format = file.type === 'image/jpeg' ? 'image/jpeg' : 'image/png'
    for (const ratio of [1, .75, .5, .375]) {
      canvas.width = Math.max(1, Math.floor(bitmap.width * ratio))
      canvas.height = Math.max(1, Math.floor(bitmap.height * ratio))
      canvas.getContext('2d').drawImage(bitmap, 0, 0, canvas.width, canvas.height)
      const blob = await new Promise(resolve => canvas.toBlob(resolve, format, .93))
      if (blob && blob.size <= maxBytes) return (await readImage(blob)).split(',')[1]
    }
    throw Error('无法将图片压缩至 12 MiB 以内。')
  } finally { bitmap.close() }
}

export function readImage(blob) {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(reader.result)
    reader.onerror = () => reject(reader.error)
    reader.readAsDataURL(blob)
  })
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
    img.dataset.nbImage = match[1]
    img.loading = 'lazy'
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
