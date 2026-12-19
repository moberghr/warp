// The estimate ExpandableText uses where nothing can be measured (no layout, as in a test renderer).

const CHARS_PER_LINE = 120;

/** The estimate used where nothing can be measured: whether `text` needs more than `lines` lines. */
export function isLong(text: string, lines: number): boolean {
  const rows = text.split('\n');

  return rows.length > lines || rows.reduce((sum, x) => sum + Math.max(1, Math.ceil(x.length / CHARS_PER_LINE)), 0) > lines;
}
