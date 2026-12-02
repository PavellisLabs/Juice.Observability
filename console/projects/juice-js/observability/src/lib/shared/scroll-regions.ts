/** What scrolls on its own on a narrow page: a table wider than the page (`.jc-table` is a scroll box below 1200 px), and the inline trace logs card. */
export const SCROLL_REGIONS = 'table.jc-table, .jc-trace-logs';

const HEADINGS = 'h1, h2, h3, h4';
let headingIds = 0;

/** The block a region belongs to: its own card or section, never anything above the page's main area (the shell is not searched). */
const CONTAINER = 'section, .jc-card, .jc-block, main, [role="main"]';

const follows = (a: Node, b: Node) => !!(a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING);

/** The nearest heading inside the region's container that comes before it. */
function precedingHeading(el: Element, container: Element): Element | null {
  // Only a heading of this very block: one inside a card, form or section of its own (a "New incident" form above the list) names that block, not this table.
  const before = [...container.querySelectorAll(HEADINGS)].filter(h => follows(h, el) && !el.contains(h) && h.closest(CONTAINER) === container);
  return before.length ? before[before.length - 1] : null;
}

/**
 * Names a scroll region: an explicit `data-scroll-label`; else the nearest heading before it inside its own container, by reference (so the name follows
 * the heading's text) unless another region sits between that heading and this one; else the container's `aria-label`, the table's caption or first column
 * header; and only as a last resort the heading's text with the region's number in its container. Nothing when it has no container.
 */
function nameRegion(el: HTMLElement): void {
  if (el.hasAttribute('aria-label') || el.hasAttribute('aria-labelledby')) return;
  const explicit = el.dataset['scrollLabel'];
  if (explicit) { el.setAttribute('aria-label', explicit); el.dataset['jcScrollNamed'] = 'label'; return; }
  const container = el.parentElement?.closest(CONTAINER);
  if (!container) return;
  const heading = precedingHeading(el, container);
  const regions = [...container.querySelectorAll(SCROLL_REGIONS)].filter(r => r.closest(CONTAINER) === container);
  const shared = !!heading && regions.some(r => r !== el && follows(heading, r) && follows(r, el));
  if (heading && !shared) {
    if (!heading.id) heading.id = `jc-scroll-h-${++headingIds}`;
    el.setAttribute('aria-labelledby', heading.id);
    el.dataset['jcScrollNamed'] = 'by';
    return;
  }
  const own = container.getAttribute('aria-label') || el.querySelector('caption')?.textContent?.trim() || el.querySelector('th')?.textContent?.trim();
  const distinct = own && !regions.some(r => r !== el && (r as HTMLElement).getAttribute('aria-label') === own);
  const label = distinct ? own : `${heading?.textContent?.trim() || 'Table'} ${regions.indexOf(el) + 1}`;
  el.setAttribute('aria-label', label);
  el.dataset['jcScrollNamed'] = 'label';
}

/**
 * A box that scrolls sideways or down must be reachable by keyboard (WCAG 2.1.1, axe scrollable-region-focusable): while its content overflows it is
 * a tab stop with a name; when it fits again, what this added is taken away. A name the template gave is kept.
 */
export function updateScrollRegion(el: HTMLElement): void {
  const overflowing = el.scrollWidth > el.clientWidth + 1 || el.scrollHeight > el.clientHeight + 1;
  if (overflowing) {
    if (!el.hasAttribute('tabindex')) { el.setAttribute('tabindex', '0'); el.dataset['jcScroll'] = 'tab'; }
    nameRegion(el);
  } else {
    if (el.dataset['jcScroll']) { el.removeAttribute('tabindex'); delete el.dataset['jcScroll']; }
    const named = el.dataset['jcScrollNamed'];
    if (named) { el.removeAttribute(named === 'by' ? 'aria-labelledby' : 'aria-label'); delete el.dataset['jcScrollNamed']; }
  }
}

interface Watch { stop: () => void; uses: number }
let active: Watch | null = null;

/**
 * Keeps every scroll region under the document (those present and those added later) accessible as above; returns the function that stops. Watching
 * is shared: a second call while one is running adds no observer, and the observers go when the last caller stops. Re-checked when a region is resized,
 * the window is resized or turned, the fonts have loaded, or the page's elements change (content that gets wider without its box changing).
 */
export function watchScrollRegions(root: Document = document): () => void {
  if (typeof ResizeObserver === 'undefined' || typeof MutationObserver === 'undefined') return () => undefined;
  if (active) {
    const shared = active;
    shared.uses++;
    let stopped = false;
    return () => { if (!stopped) { stopped = true; if (--shared.uses === 0) shared.stop(); } };
  }
  const regions = new Set<HTMLElement>();
  const resize = new ResizeObserver(entries => { for (const e of entries) updateScrollRegion(e.target as HTMLElement); });
  const adopt = (el: Element) => { if (!regions.has(el as HTMLElement)) { regions.add(el as HTMLElement); resize.observe(el); } updateScrollRegion(el as HTMLElement); };
  const scan = (node: ParentNode) => {
    if (node instanceof Element && node.matches(SCROLL_REGIONS)) adopt(node);
    node.querySelectorAll(SCROLL_REGIONS).forEach(adopt);
  };
  const recheck = () => {
    for (const el of regions) {
      if (!el.isConnected) { regions.delete(el); resize.unobserve(el); } else updateScrollRegion(el);
    }
  };
  // A throttle, not a debounce: a stream of changes (a log tail, a chart) is re-checked at least every 250 ms, not never.
  let pending: ReturnType<typeof setTimeout> | undefined;
  let stopped = false;
  const later = () => { if (pending === undefined && !stopped) pending = setTimeout(() => { pending = undefined; recheck(); }, 250); };
  scan(root);
  const mutations = new MutationObserver(records => {
    for (const r of records) r.addedNodes.forEach(n => { if (n instanceof Element) scan(n); });
    later();
  });
  mutations.observe(root.body, { childList: true, subtree: true });
  const win = root.defaultView;
  win?.addEventListener('resize', later);
  win?.addEventListener('orientationchange', later);
  void root.fonts?.ready.then(later);
  const watch: Watch = {
    uses: 1,
    stop: () => {
      stopped = true;
      clearTimeout(pending);
      resize.disconnect();
      mutations.disconnect();
      win?.removeEventListener('resize', later);
      win?.removeEventListener('orientationchange', later);
      regions.clear();
      active = null;
    },
  };
  active = watch;
  let released = false;
  return () => { if (!released) { released = true; if (--watch.uses === 0) watch.stop(); } };
}
