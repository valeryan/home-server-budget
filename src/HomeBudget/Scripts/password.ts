// The eye in a password field shows what was typed, and hides it again.

const REVEAL = '[data-reveal]'

function reveal(button: Element, isShown: boolean): void {
  const field = button.parentElement?.querySelector('input')
  if (!field) return
  field.type = isShown ? 'text' : 'password'
  button.ariaLabel = isShown ? 'Hide password' : 'Show password'
}

const eyeOf = (event: Event) => (event.target instanceof Element ? event.target.closest(REVEAL) : null)

// The field keeps the cursor, so a phone's keyboard stays open.
document.addEventListener('mousedown', (event) => {
  if (eyeOf(event)) event.preventDefault()
})

document.addEventListener('click', (event) => {
  const button = eyeOf(event)
  if (button) reveal(button, button.parentElement?.querySelector('input')?.type === 'password')
})

// Hidden again before it's sent, so the browser treats it as a password and never as text to suggest later.
document.addEventListener(
  'submit',
  (event) => {
    if (event.target instanceof Element) for (const button of event.target.querySelectorAll(REVEAL)) reveal(button, false)
  },
  true,
)
