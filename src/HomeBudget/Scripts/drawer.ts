// Opens the side panel as a real dialog, so the browser keeps the keyboard inside it and Escape closes it.

function openDrawer(drawer: HTMLDialogElement): void {
  if (drawer.open) return
  // The page's scrollbar goes away while the panel is open, so the styles need to know how wide it was.
  document.documentElement.style.setProperty('--bar', `${window.innerWidth - document.documentElement.clientWidth}px`)
  drawer.showModal()
}

interface Window {
  openDrawer: typeof openDrawer
}

window.openDrawer = openDrawer
