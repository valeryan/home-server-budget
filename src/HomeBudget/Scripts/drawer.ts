// Opens the side panel as a real dialog, so the browser keeps the keyboard inside it and Escape closes it.

function openDrawer(drawer: HTMLDialogElement): void {
  if (drawer.open) return
  // The page's scrollbar goes away while the panel is open, so the styles need to know how wide it was.
  document.documentElement.style.setProperty('--bar', `${window.innerWidth - document.documentElement.clientWidth}px`)
  drawer.showModal()
}

function clearProblems(): void {
  for (const old of document.querySelectorAll('[data-wrong]'))
    for (const name of ['data-wrong', 'aria-invalid', 'aria-describedby']) old.removeAttribute(name)
}

// Marks the field a save was refused for, says why to a screen reader, and goes there. The message is the element with the same id and "-wrong".
// The styles only show it while the field is marked.
function goToProblem(id: string | null): void {
  clearProblems()
  const field = id === null ? null : document.getElementById(id)
  if (!field) return
  field.setAttribute('data-wrong', '')
  field.setAttribute('aria-invalid', 'true')
  field.setAttribute('aria-describedby', `${id}-wrong`)
  field.focus()
  // A field next to it can fix it too, such as the interest rate when a payment is too low.
  const group = field.closest('.fund') ?? field.closest('fieldset') ?? field
  group.addEventListener('input', clearProblems, { once: true })
}

interface Window {
  openDrawer: typeof openDrawer
  goToProblem: typeof goToProblem
}

window.openDrawer = openDrawer
window.goToProblem = goToProblem
