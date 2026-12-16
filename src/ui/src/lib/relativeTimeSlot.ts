// The room a ticking label keeps inside a table cell. Tables size their columns from their content, so
// without it every tick that changes the label's length ("9 seconds ago" -> "10 seconds ago" ->
// "1 minute ago") moves every column after it. Only in a <td>: in running text the same minimum width
// would be a hole in the sentence.
//
// Sized for the longest label each tense can show, "(59 seconds ago)" and "(overdue by 59 seconds)",
// which are 12ch and 17ch in the dashboard font. Left-aligned, so the label starts at one place in a
// right-aligned column too. Whole class names, because Tailwind only generates what it can read here.
const SLOT = {
  past: 'tabular-nums [td_&]:inline-block [td_&]:text-left [td_&]:min-w-[13ch]',
  countdown: 'tabular-nums [td_&]:inline-block [td_&]:text-left [td_&]:min-w-[18ch]',
} as const;

export function relativeSlotClass(tense: 'past' | 'countdown' = 'past'): string {
  return SLOT[tense];
}
