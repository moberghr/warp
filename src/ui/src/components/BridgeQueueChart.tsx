import { useRef, useEffect } from 'react';
import { Chart, BarController, BarElement, LineController, LineElement, PointElement, LinearScale, TimeScale, Tooltip, Legend } from 'chart.js';
import 'chartjs-adapter-luxon';
import type { BridgeQueuePoint } from '@/types/bridges';
import { coveredMinutes, perMinute } from '@/pages/bridges/bridgeQueueModel';

Chart.register(BarController, BarElement, LineController, LineElement, PointElement, LinearScale, TimeScale, Tooltip, Legend);

export interface QueueSeries {
  label: string;
  color: string;
  /** Dashed line, so a series that often equals another (sent vs received on one queue) stays visible. */
  dashed?: boolean;
  value: (point: BridgeQueuePoint) => number;
}

// One chart of a queue's series over the window. `rate` plots each series per minute as lines (throughput); otherwise
// stacked bars of counts per bucket (failures). Rebuilt when the points change, reading the theme at that moment.
export function BridgeQueueChart({ points, windowEnd, series, rate, yLabel, empty, height = 220 }: {
  points: BridgeQueuePoint[];
  /** The window's end: the newest bucket's rate is over the minutes it has covered so far. */
  windowEnd: string;
  series: QueueSeries[];
  rate: boolean;
  yLabel: string;
  empty: string;
  height?: number;
}) {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const hasData = points.some((p) => series.some((s) => s.value(p) > 0));

  useEffect(() => {
    if (!canvasRef.current || !hasData) {
      return;
    }

    const isDark = document.documentElement.classList.contains('dark');
    const gridColor = isDark ? 'rgba(255,255,255,0.08)' : 'rgba(0,0,0,0.08)';
    const textColor = isDark ? '#888' : '#666';

    const chart = new Chart(canvasRef.current, {
      type: rate ? 'line' : 'bar',
      data: {
        datasets: series.map((s) => ({
          label: s.label,
          borderColor: s.color,
          backgroundColor: s.color,
          pointRadius: 0,
          borderWidth: 2,
          borderDash: s.dashed ? [6, 4] : undefined,
          stack: rate ? undefined : 's',
          data: points.map((p) => ({ x: new Date(p.start).getTime(), y: rate ? perMinute(s.value(p), coveredMinutes(p.start, p.minutes, windowEnd)) : s.value(p) })),
        })),
      },
      options: {
        responsive: true,
        maintainAspectRatio: false,
        animation: false,
        interaction: { mode: 'index', intersect: false },
        scales: {
          // Buckets are minutes long at the finest, so ticks never go below minutes (a short span ticked in seconds).
          x: { type: 'time', time: { minUnit: 'minute' }, grid: { color: gridColor }, ticks: { color: textColor, font: { size: 10 }, maxRotation: 0, autoSkip: true } },
          y: {
            stacked: !rate,
            beginAtZero: true,
            title: { display: true, text: yLabel, color: textColor, font: { size: 10 } },
            ticks: { color: textColor, font: { size: 10 } },
            grid: { color: gridColor },
          },
        },
        plugins: { legend: { labels: { color: textColor, boxWidth: 12, font: { size: 11 } } } },
      },
    });

    return () => chart.destroy();
  }, [points, windowEnd, series, rate, yLabel, hasData]);

  if (!hasData) {
    return <div className="flex items-center justify-center text-sm text-muted-foreground" style={{ height }}>{empty}</div>;
  }

  return (
    <div style={{ height }}>
      <canvas ref={canvasRef} />
    </div>
  );
}
