/** What scrolls on its own on a narrow page: a table wider than the page (`.jc-table` is a scroll box below 1200 px), and the inline trace logs card. */
export const SCROLL_REGIONS = 'table.jc-table, .jc-trace-logs';

const HEADINGS = 'h1, h2, h3, h4';
let headingIds = 0;

/** The heading just before an element: the closest one that precedes it in the document, within the page (not a later heading, not another block's). */
function precedingHeading(el: Element): Element | null {
  for (let node: Element | null = el; node && node !== el.ownerDocument.body; node = node.parentElement) {
    for (let sibling = node.previousElementSibling; sibling; sibling = sibling.previousElementSibling) {
      if (sibling.matches(HEADINGS)) return sibling;
      const inside = sibling.querySelectorAll(HEADINGS);
      if (inside.length) return inside[inside.length - 1];
    }
  }
  return null;
}

/** Names a scroll region: an explicit `data-scroll-label`, else the heading before it, by reference (so the name follows the heading's text). Nothing when there is neither. */
function nameRegion(el: HTMLElement): void {
  if (el.hasAttribute('aria-label') || el.hasAttribute('aria-labelledby')) return;
  const explicit = el.dataset['scrollLabel'];
  if (explicit) { el.setAttribute('aria-label', explicit); el.dataset['jcScrollNamed'] = 'label'; return; }
  const heading = precedingHeading(el);
  if (heading) {
    if (!heading.id) heading.id = `jc-scroll-h-${++headingIds}`;
    el.setAttribute('aria-labelledby', heading.id);
    el.dataset['jcScrollNamed'] = 'by';
  }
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
  let pending: ReturnType<typeof setTimeout> | undefined;
  const later = () => { clearTimeout(pending); pending = setTimeout(recheck, 50); };
  scan(root);
  const mutations = new MutationObserver(records => {
    for (const r of records) r.addedNodes.forEach(n => { if (n instanceof Element) scan(n); });
    later();
  });
  mutations.observe(root.body, { childList: true, subtree: true, characterData: true });
  const win = root.defaultView;
  win?.addEventListener('resize', later);
  win?.addEventListener('orientationchange', later);
  void root.fonts?.ready.then(later);
  const watch: Watch = {
    uses: 1,
    stop: () => {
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
  let stopped = false;
  return () => { if (!stopped) { stopped = true; if (--watch.uses === 0) watch.stop(); } };
}
