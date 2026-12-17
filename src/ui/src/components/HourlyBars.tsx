import { DASHBOARD_LOCALE } from '@/utils/format';

const label = (hour: Date) => hour.toLocaleString(DASHBOARD_LOCALE, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });

// Dependency-free hourly volume bars: one slot per hour, the empty ones included, so the bars keep their width and the
// time axis reads left to right.
export function HourlyBars({ slots, name, height = 80, className = 'text-primary' }: {
  slots: { hour: Date; count: number }[];
  name: string;
  height?: number;
  className?: string;
}) {
  if (slots.length === 0) return null;

  const width = 640;
  const max = Math.max(1, ...slots.map((x) => x.count));
  const gap = 2;
  const barWidth = Math.max(1, (width - gap * (slots.length - 1)) / slots.length);

  return (
    <div>
      <svg width="100%" height={height} viewBox={`0 0 ${width} ${height}`} preserveAspectRatio="none" className={className} role="img" aria-label={name}>
        {slots.map((x, i) => {
          const h = x.count > 0 ? Math.max(2, (x.count / max) * (height - 2)) : 1;

          return (
            <rect key={x.hour.getTime()} x={i * (barWidth + gap)} y={height - h} width={barWidth} height={h} rx={1} fill="currentColor" opacity={x.count > 0 ? 0.75 : 0.12}>
              <title>{`${label(x.hour)}: ${x.count.toLocaleString(DASHBOARD_LOCALE)}`}</title>
            </rect>
          );
        })}
      </svg>
      <div className="mt-1 flex justify-between text-xs text-muted-foreground tabular-nums">
        <span>{label(slots[0].hour)}</span>
        <span>{`peak ${max.toLocaleString(DASHBOARD_LOCALE)} / hour`}</span>
        <span>{label(slots[slots.length - 1].hour)}</span>
      </div>
    </div>
  );
}
