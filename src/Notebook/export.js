import { md, diagrams, render } from './markdown.js'
import { dataURL, fileURL, imageData, isEmbedded, readImage } from './table-images.js'

// Never fetch an arbitrary src from the document. Only the host-provided
// resource map and drawing layer can name files. Materialize each original
// once per export, not the smaller image currently visible in the editor.
async function embedImages(article, objects) {
  const originals = new Map()
  async function original(data) {
    const url = fileURL(data)
    if (!url && isEmbedded(data)) return data
    if (originals.has(url)) return originals.get(url)
    if (url) {
      const response = await fetch(url, {credentials:'omit', redirect:'error'})
      if (response.ok) {
        const blob = await response.blob()
        const body = (await readImage(blob)).split(',')[1]
        if (isEmbedded(body)) {
          originals.set(url, body)
          return body
        }
      }
    }
    throw Error('无法读取笔记中的原图，请检查资料库后重试。')
  }
  for (const img of article.querySelectorAll('img[data-nb-image]')) {
    img.src = dataURL(await original(imageData(img.dataset.nbImage)))
    img.removeAttribute('loading')
  }
  for (const object of objects)
    if (object.type === 'Image') object.content = await original(object.content)
}

export async function save({ source, title, settings, send, format, objects, right, bottom }) {
  const esc = md.utils.escapeHtml
  const paper = document.getElementById('paper')
  const visibleWidth = document.getElementById('scroll').clientWidth / Number(getComputedStyle(paper).zoom || 1)
  const width = Math.ceil(Math.max(visibleWidth, right, 350))
  const wrap = document.createElement('div')
  wrap.style.cssText = `position:absolute;left:-${width+100}px;top:0;width:${width}px`
  const sheet = document.createElement('div')
  sheet.className = 'sheet'
  sheet.style.cssText = `width:${width}px;min-height:${Math.max(240,bottom)}px;zoom:1`
  const text = settings.plain ? `<div style="white-space:pre-wrap">${esc(source)}</div>` : render(source)
  sheet.innerHTML = `<header><div class="heading">${esc(title)}</div><time>${esc(document.querySelector('time').textContent)}</time></header>
    <main${settings.ruled === false ? ' class="unruled"' : ''} style="min-height:${Math.max(112,bottom-128)}px"><article class="prose" style="max-width:${Math.max(80,visibleWidth-102)}px">${text}</article></main>`
  wrap.append(sheet)
  document.body.append(wrap)
  try {
    const article = sheet.querySelector('article')
    await embedImages(article, objects)
    await diagrams(article)
    await document.fonts.ready
    await Promise.all([...article.querySelectorAll('img')].map(i =>
      i.dataset.nbImage ? i.decode() : i.decode().catch(()=>{})))
    const pdf = format === 'pdf'
    const row = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--row')) || 40
    const page = pdf ? Math.max(row*5, Math.floor((width*Math.SQRT2-8)/row)*row) : 0
    const contentHeight = Math.ceil(sheet.offsetHeight)
    const pages = pdf ? Math.max(1, Math.ceil((contentHeight-8)/page)) : 1
    const height = pdf ? pages*page+8 : contentHeight+12
    sheet.style.height = height+'px'
    if (pdf) sheet.querySelector('main').style.minHeight = (height-128)+'px'
    sheet.append(drawLayer(objects, width, height))
    const css = [...document.styleSheets].flatMap(s => [...s.cssRules].map(r => r.cssText)).join('\n')
    if (format === 'html') {
      const layer = objects.length ? `<template id="noteboard-layer">${esc(JSON.stringify({version:1,objects}))}</template>` : ''
      const html = `<!doctype html><html lang="zh-CN" style="${esc(document.documentElement.style.cssText)}"><head><meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data: https:; style-src 'unsafe-inline'; font-src data:">
<title>${esc(title)}</title><style>${css.replace(/<\/style/gi,'<\\/style')}\nbody{overflow:auto}.sheet{margin:auto}</style></head>
<body>${sheet.outerHTML}<template id="noteboard-source">${esc(source)}</template>${layer}</body></html>`
      send('result',{ html })
      return
    }
    const pageHeight = pdf ? page+8 : height
    const scale = Math.min(2, 4096/width, 16000/pageHeight, Math.sqrt(30000000/(width*pageHeight)))
    if (!pdf && scale < .25) throw Error('笔记过长，建议改用分页 PDF。')
    const fragment = sheet.cloneNode(true)
    const styles = document.createElement('style')
    styles.textContent = css
    fragment.prepend(styles)
    fragment.style.cssText += ';' + document.documentElement.style.cssText + ';zoom:1'
    const markup = new XMLSerializer().serializeToString(fragment)
    const backgroundColor = getComputedStyle(sheet).backgroundColor
    for (let i=0; i<pages; i++) {
      const y = i*page + (i && pdf ? 8:0)
      const h = pdf ? page+(i?0:8) : height
      // Serialize the sheet without its off-screen staging container.
      const svg = '<svg xmlns="http://www.w3.org/2000/svg" width="'+width+'" height="'+h+'" viewBox="0 '+y+' '+width+' '+h+'"><foreignObject width="'+width+'" height="'+height+'">'+markup+'</foreignObject></svg>'
      const img = new Image()
      img.src = 'data:' + 'image/svg+xml;charset=utf-8,' + encodeURIComponent(svg)
      await img.decode()
      const canvas = document.createElement('canvas')
      canvas.width = Math.ceil(width*scale)
      canvas.height = Math.ceil(h*scale)
      const ctx = canvas.getContext('2d')
      ctx.fillStyle = backgroundColor
      ctx.fillRect(0,0,canvas.width,canvas.height)
      ctx.drawImage(img,0,0,canvas.width,canvas.height)
      const image = canvas.toDataURL(pdf ? 'image/jpeg' : 'image/png', .94).split(',')[1]
      if (!image) throw Error('图像超出可导出的尺寸。')
      send('result',{ image, page:i, pages, width:canvas.width, height:canvas.height })
      canvas.width=canvas.height=0
    }
  } finally { wrap.remove() }
}

function drawLayer(objects, width, height) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg','svg')
  svg.setAttribute('width',width)
  svg.setAttribute('height',height)
  svg.style.cssText = 'position:absolute;left:0;top:0;pointer-events:none'
  const make = (type, attrs) => {
    const el = document.createElementNS(svg.namespaceURI,type)
    for (const [k,v] of Object.entries(attrs)) el.setAttribute(k,v)
    svg.append(el)
    return el
  }
  for (const o of objects) {
    const {x,y,w,h,content} = o
    const color = '#'+(o.displayColor ?? o.color).toString(16).padStart(6,'0')
    const style = {stroke:color, 'stroke-width':o.width, opacity:(o.alpha ?? 255)/255,
      'stroke-linecap':'round','stroke-linejoin':'round',fill:'none'}
    switch(o.type) {
      case 'Image':
        make('image',{x,y,width:w,height:h,href:dataURL(content),preserveAspectRatio:'none'})
        break
      case 'Text': {
        const el = make('foreignObject',{x,y,width:w+4,height:h+8})
        const text = document.createElement('div')
        text.style.cssText = `color:${color};font-size:${o.fontSize}px;line-height:1.3;white-space:pre-wrap;overflow-wrap:anywhere`
        text.style.fontFamily = o.fontFamily
        text.textContent = content
        el.append(text)
        break
      }
      case 'Rectangle': make('rect',{...style,x,y,width:w,height:h}); break
      case 'Ellipse': make('ellipse',{...style,cx:x+w/2,cy:y+h/2,rx:w/2,ry:h/2}); break
      case 'Arrow':
      case 'Line': {
        make('line',{...style,x1:x,y1:y,x2:x+w,y2:y+h})
        if (o.type === 'Arrow') {
          const angle = Math.atan2(h,w), len = Math.min(Math.hypot(w,h)*.45,12+o.width*2)
          for (const a of [angle-.55,angle+.55])
            make('line',{...style,x1:x+w,y1:y+h,x2:x+w-len*Math.cos(a),y2:y+h-len*Math.sin(a)})
        }
        break
      }
      case 'Ink': {
        const p = o.samples
        let d = `M ${x+p[0]} ${y+p[1]} l 0.01 0`
        for (let i=3;i<p.length;i+=3) d+=` L ${x+p[i]} ${y+p[i+1]}`
        make('path',{...style,d})
        break
      }
    }
  }
  return svg
}
