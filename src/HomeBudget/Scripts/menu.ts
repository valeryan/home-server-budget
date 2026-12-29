// Going somewhere from a menu closes it. The browser only does that for a press outside it.

document.addEventListener("click", (event) => {
  const link = event.target instanceof Element ? event.target.closest("a") : null
  link?.closest<HTMLElement>("[popover]")?.hidePopover()
})
