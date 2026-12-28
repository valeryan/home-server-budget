// Shows a small notice while the connection is down and gets the page working again without help.
// Reloading loses only what was being typed and not saved yet.

const RETRY_MS = 3000

const notice = document.querySelector<HTMLDialogElement>('#components-reconnect-modal')
let recovering = false

function show(): void {
  if (notice && !notice.open) notice.showModal()
}

function hide(): void {
  notice?.close()
}

async function recover(): Promise<void> {
  if (recovering) return
  recovering = true
  show()

  for (;;) {
    try {
      if ((await Blazor.reconnect()) || (await Blazor.resumeCircuit())) {
        hide()
        break
      }
      // The server is up but has forgotten this page, which is what happens after a restart.
      location.reload()
      return
    } catch {
      await new Promise((resolve) => setTimeout(resolve, RETRY_MS))
    }
  }

  recovering = false
}

notice?.addEventListener('components-reconnect-state-changed', (event) => {
  const { state } = (event as CustomEvent<{ state: ReconnectState }>).detail
  switch (state) {
    case 'show':
      show()
      break
    case 'hide':
      hide()
      break
    case 'rejected':
      location.reload()
      break
    case 'failed':
    case 'paused':
    case 'resume-failed':
      void recover()
      break
  }
})
