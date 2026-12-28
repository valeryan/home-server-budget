// Spreadsheet-style movement for tables marked with data-grid: Enter and the up and down arrows move
// between rows, and landing on a cell selects its contents. Leaving a cell is what saves it.

function gridCell(target: EventTarget | null): HTMLInputElement | null {
  return target instanceof HTMLInputElement && target.closest('[data-grid]') ? target : null
}

document.addEventListener('focusin', (event) => {
  const cell = gridCell(event.target)
  if (cell?.type === 'text') cell.select()
})

document.addEventListener('keydown', (event) => {
  const cell = gridCell(event.target)
  if (!cell) return

  const down = event.key === 'ArrowDown' || (event.key === 'Enter' && !event.shiftKey)
  const up = event.key === 'ArrowUp' || (event.key === 'Enter' && event.shiftKey)
  if (!down && !up) return
  event.preventDefault()

  const column = cell.dataset.column
  const cells = [
    ...(cell.closest('[data-grid]')?.querySelectorAll<HTMLInputElement>('input[data-column]') ?? []),
  ].filter((candidate) => candidate.dataset.column === column)

  const next = cells[cells.indexOf(cell) + (down ? 1 : -1)]
  if (next) next.focus()
  else cell.blur()
})
