// Sends a photo of a receipt as soon as it's picked. It's made smaller first, which also leaves out where it was taken.
// This doesn't use the page's live connection, because a phone can drop that while the camera is open.

const SHORT_SIDE = 1200
const LONG_SIDE = 4000
const QUALITY = 0.8
const TELL_AGAIN_MS = 1000
const TELL_TIMES = 60

async function shrink(file: File): Promise<Blob> {
  const picture = new Image()
  picture.src = URL.createObjectURL(file)
  try {
    await picture.decode()
    const { naturalWidth: width, naturalHeight: height } = picture
    const scale = Math.min(1, SHORT_SIDE / Math.min(width, height), LONG_SIDE / Math.max(width, height))
    const canvas = document.createElement('canvas')
    canvas.width = Math.round(width * scale)
    canvas.height = Math.round(height * scale)
    canvas.getContext('2d')?.drawImage(picture, 0, 0, canvas.width, canvas.height)
    return await new Promise((resolve, reject) =>
      canvas.toBlob((blob) => (blob ? resolve(blob) : reject(new Error('No picture'))), 'image/jpeg', QUALITY),
    )
  } finally {
    URL.revokeObjectURL(picture.src)
  }
}

/** The new receipt's number, or what went wrong. */
async function send(form: HTMLFormElement, file: File): Promise<string> {
  let photo: Blob
  try {
    photo = await shrink(file)
  } catch {
    return 'unreadable'
  }
  const body = new FormData(form)
  body.set('photo', photo, 'receipt.jpg')
  try {
    const answer = await fetch(form.action, { method: 'POST', body })
    const said = await answer.text()
    return answer.ok && /^\d+$/.test(said) ? said : 'refused'
  } catch {
    return 'offline'
  }
}

/** Tells the page, and keeps telling it until it has heard, because it may still be reconnecting. */
async function tell(form: HTMLFormElement, answer: string): Promise<void> {
  const ear = form.querySelector<HTMLInputElement>('[data-answer]')
  if (!ear) return
  for (let time = 0; time < TELL_TIMES && form.isConnected && ear.dataset.answer !== answer; time++) {
    ear.value = answer
    ear.dispatchEvent(new Event('change', { bubbles: true }))
    await new Promise((resolve) => setTimeout(resolve, TELL_AGAIN_MS))
  }
}

document.addEventListener('change', (event) => {
  const picker = event.target
  if (!(picker instanceof HTMLInputElement) || picker.type !== 'file') return
  const form = picker.closest<HTMLFormElement>('form[data-receipt]')
  const file = picker.files?.[0]
  if (!form || !file || form.ariaBusy === 'true') return
  form.ariaBusy = 'true'
  void send(form, file).then((answer) => {
    // Picking the same photo again has to count as a change.
    picker.value = ''
    form.ariaBusy = 'false'
    return tell(form, answer)
  })
})
