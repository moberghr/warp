import { useLayoutEffect, useRef, useState, type CSSProperties } from 'react';
import { cn } from '@/lib/utils';
import { isLong } from '@/lib/textClamp';

// A message or an exception as the server sent it: its line breaks kept, and a long unbroken word (a type name, a
// URL) wrapped inside its box instead of running out of it. A long text shows its first `lines` lines with a toggle
// to read the rest: some libraries put a whole stack trace into an exception's message, which made the job history
// card as tall as the page and repeated the exception box below it.
//
// Whether the toggle is offered is measured where there is layout (the clamped box is shorter than its content). With
// no layout to measure (a test renderer) it is estimated from the text: more lines than `lines`, or more characters
// than `lines` full lines would hold.

export interface ExpandableTextProps {
  text: string;
  /** Lines shown while collapsed. */
  lines?: number;
  /** `pre` for an exception or stack trace (monospace by the caller's class), `p` for a message. */
  as?: 'p' | 'pre';
  className?: string;
  moreLabel?: string;
  lessLabel?: string;
}

export function ExpandableText({
  text,
  lines = 4,
  as = 'p',
  className,
  moreLabel = 'Show more',
  lessLabel = 'Show less',
}: ExpandableTextProps) {
  const [expanded, setExpanded] = useState(false);
  const [measured, setMeasured] = useState<boolean | null>(null);
  const ref = useRef<HTMLElement | null>(null);

  useLayoutEffect(() => {
    const el = ref.current;
    if (!el || expanded) {
      return;
    }

    const measure = () => {
      // No layout (clientHeight 0): leave it to the estimate.
      setMeasured(el.clientHeight > 0 ? el.scrollHeight > el.clientHeight + 1 : null);
    };
    measure();

    if (typeof ResizeObserver === 'undefined') {
      return;
    }

    const observer = new ResizeObserver(measure);
    observer.observe(el);

    return () => observer.disconnect();
  }, [text, lines, expanded]);

  const canExpand = expanded || (measured ?? isLong(text, lines));
  const clamp: CSSProperties | undefined = expanded
    ? undefined
    : { display: '-webkit-box', WebkitBoxOrient: 'vertical', WebkitLineClamp: lines, overflow: 'hidden' };
  const Tag = as;

  return (
    <div className="min-w-0">
      <Tag
        ref={(el: HTMLElement | null) => {
          ref.current = el;
        }}
        className={cn('whitespace-pre-wrap [overflow-wrap:anywhere]', className)}
        style={clamp}
        data-clamped={expanded ? undefined : ''}
      >
        {text}
      </Tag>
      {canExpand && (
        <button
          type="button"
          aria-expanded={expanded}
          onClick={() => setExpanded((x) => !x)}
          className="mt-1 text-xs text-muted-foreground hover:text-foreground"
        >
          {expanded ? lessLabel : moreLabel}
        </button>
      )}
    </div>
  );
}
