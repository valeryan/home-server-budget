// The eye in a password field shows what was typed, and hides it again. A field to confirm a password says when it differs.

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

// Said before it's sent, because the page that comes back after a refusal has both passwords empty. The server checks too.
document.addEventListener('input', (event) => {
  const form = event.target instanceof HTMLInputElement ? event.target.form : null
  const again = form?.querySelector<HTMLInputElement>('[data-same-as]')
  const first = again && document.getElementById(again.dataset.sameAs ?? '')
  if (first instanceof HTMLInputElement) again?.setCustomValidity(again.value === first.value ? '' : "These passwords don't match.")
})

// An invite works once, so pressing twice would show that it's used up instead of the new account.
document.addEventListener('submit', (event) => {
  if (!(event.target instanceof HTMLFormElement) || !event.target.matches('[data-once]')) return
  if (event.target.ariaBusy === 'true') event.preventDefault()
  event.target.ariaBusy = 'true'
})

// Going back can bring the page back just as it was left.
window.addEventListener('pageshow', () => {
  for (const form of document.querySelectorAll('[data-once]')) form.ariaBusy = null
})

// A checkbox that takes the place of a field. The style sheet hides the field, and it's only needed while it shows.
document.addEventListener('change', (event) => {
  if (!(event.target instanceof HTMLInputElement) || !event.target.dataset.insteadOf) return
  const field = document.getElementById(event.target.dataset.insteadOf)
  if (!(field instanceof HTMLInputElement)) return
  field.required = !event.target.checked
  field.disabled = event.target.checked
  if (field.required) field.focus()
})
