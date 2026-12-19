import { describe, expect, it } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { isLong } from '@/lib/textClamp';
import { ExpandableText } from './ExpandableText';

// A job history message, an exception: line breaks kept, long words wrapped inside the box, and a long text clamped
// to its first lines with a toggle. jsdom has no layout, so the toggle here comes from the text estimate.

const STACK = Array.from({ length: 30 }, (_, i) => `   at Acme.Orders.Handler.Step${i}() in Handler.cs:line ${i}`).join('\n');

describe('ExpandableText', () => {
  it('keeps line breaks and wraps long words, with no toggle for a short message', () => {
    render(<ExpandableText text={'first line\nsecond line'} />);

    const p = screen.getByText((_, el) => el?.tagName === 'P' && el.textContent === 'first line\nsecond line');
    expect(p.className).toContain('whitespace-pre-wrap');
    expect(p.className).toContain('[overflow-wrap:anywhere]');
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('clamps a long message to its first lines and toggles Show more / Show less', () => {
    render(<ExpandableText text={STACK} lines={4} />);

    const p = document.querySelector('p') as HTMLElement;
    expect(p.hasAttribute('data-clamped')).toBe(true);
    expect(p.style.overflow).toBe('hidden');
    const toggle = screen.getByRole('button', { name: 'Show more' });
    expect(toggle.getAttribute('aria-expanded')).toBe('false');

    fireEvent.click(toggle);
    expect(p.hasAttribute('data-clamped')).toBe(false);
    expect(p.style.overflow).toBe('');
    expect(screen.getByRole('button', { name: 'Show less' }).getAttribute('aria-expanded')).toBe('true');

    fireEvent.click(screen.getByRole('button', { name: 'Show less' }));
    expect(p.hasAttribute('data-clamped')).toBe(true);
    expect(p.style.overflow).toBe('hidden');
  });

  it('renders an exception as a pre with the Expand / Collapse labels, and no fixed scroll box', () => {
    render(<ExpandableText as="pre" text={STACK} lines={12} moreLabel="Expand" lessLabel="Collapse" className="text-xs" />);

    const pre = document.querySelector('pre') as HTMLElement;
    expect(pre.className).not.toContain('max-h-60');
    expect(pre.hasAttribute('data-clamped')).toBe(true);

    fireEvent.click(screen.getByRole('button', { name: 'Expand' }));
    expect(pre.hasAttribute('data-clamped')).toBe(false);
    expect(screen.getByRole('button', { name: 'Collapse' })).toBeTruthy();
  });
});

describe('isLong', () => {
  it.each([
    ['one line', 4, false],
    ['a\nb\nc\nd', 4, false],
    ['a\nb\nc\nd\ne', 4, true],
    ['x'.repeat(480), 4, false],
    ['x'.repeat(481), 4, true],
    ['Acme.' + 'VeryLongTypeName'.repeat(40), 3, true],
  ])('%#: %s over %i lines -> %s', (text, lines, expected) => {
    expect(isLong(text, lines)).toBe(expected);
  });
});
