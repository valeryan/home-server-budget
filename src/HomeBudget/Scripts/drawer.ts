// Opens the side panel as a real dialog, so the browser keeps the keyboard inside it and Escape closes it.

function openDrawer(drawer: HTMLDialogElement): void {
  if (!drawer.open) drawer.showModal()
}

interface Window {
  openDrawer: typeof openDrawer
}

window.openDrawer = openDrawer
