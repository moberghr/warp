import { useOutletContext } from 'react-router-dom';
import type { WarpAddonsInfo } from '@/types';

/** What MainLayout hands the page it renders, through its <Outlet>. */
export interface LayoutOutletContext {
  /** The addon probe's answer, or null until it lands (and when it failed). */
  addons: WarpAddonsInfo | null;
}

/**
 * The layout's addon probe, for a page that has to gate a request on it the way the nav gates an item.
 * The layout makes that one discovery call per session; a page asking again would double it.
 *
 * Null before the probe answers and for a page rendered outside the layout, which a caller must read
 * as "not known yet", never as "off": gate the request on the flag being true.
 */
export function useLayoutAddons(): WarpAddonsInfo | null {
  return useOutletContext<LayoutOutletContext | undefined>()?.addons ?? null;
}
