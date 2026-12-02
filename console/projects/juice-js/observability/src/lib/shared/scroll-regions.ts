/** What scrolls on its own on a narrow page: a table wider than the page (`.jc-table` is a scroll box below 1200 px), and the inline trace logs card. */
export const SCROLL_REGIONS = 'table.jc-table, .jc-trace-logs';

/** What names a scroll region: the heading of the block it sits in (or the page's), then "table". */
function nameOf(el: Element): string {
  const heading = el.closest('section, .jc-card')?.querySelector('h2, h3')?.textContent?.trim() || el.ownerDocument.querySelector('h1')?.textContent?.trim();
  return heading ? `${heading} table` : 'Table';
}

/**
 * A box that scrolls sideways or down must be reachable by keyboard (WCAG 2.1.1, axe scrollable-region-focusable): while its content overflows it is
 * a tab stop with a name; when it fits again, what this added is taken away. A name the template gave is kept.
 */
export function updateScrollRegion(el: HTMLElement): void {
  const overflowing = el.scrollWidth > el.clientWidth + 1 || el.scrollHeight > el.clientHeight + 1;
  if (overflowing) {
    if (!el.hasAttribute('tabindex')) { el.setAttribute('tabindex', '0'); el.dataset['jcScroll'] = 'tab'; }
    if (!el.hasAttribute('aria-label') && !el.hasAttribute('aria-labelledby')) { el.setAttribute('aria-label', nameOf(el)); el.dataset['jcScrollLabel'] = 'yes'; }
  } else {
    if (el.dataset['jcScroll']) { el.removeAttribute('tabindex'); delete el.dataset['jcScroll']; }
    if (el.dataset['jcScrollLabel']) { el.removeAttribute('aria-label'); delete el.dataset['jcScrollLabel']; }
  }
}

/** Keeps every scroll region under `root` (those present and those added later) accessible as above; returns the function that stops. */
export function watchScrollRegions(root: Document = document): () => void {
  if (typeof ResizeObserver === 'undefined' || typeof MutationObserver === 'undefined') return () => undefined;
  const resize = new ResizeObserver(entries => { for (const e of entries) updateScrollRegion(e.target as HTMLElement); });
  const seen = new WeakSet<Element>();
  const adopt = (el: Element) => { if (!seen.has(el)) { seen.add(el); resize.observe(el); updateScrollRegion(el as HTMLElement); } };
  const scan = (node: ParentNode) => {
    if (node instanceof Element && node.matches(SCROLL_REGIONS)) adopt(node);
    node.querySelectorAll(SCROLL_REGIONS).forEach(adopt);
  };
  scan(root);
  const mutations = new MutationObserver(records => { for (const r of records) r.addedNodes.forEach(n => { if (n instanceof Element) scan(n); }); });
  mutations.observe(root.body, { childList: true, subtree: true });
  return () => { resize.disconnect(); mutations.disconnect(); };
}
