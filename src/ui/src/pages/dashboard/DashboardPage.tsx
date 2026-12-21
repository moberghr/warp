import { useState, useEffect, useRef, useCallback, useMemo } from 'react';
import { useLivePoll } from '@/hooks/useLivePoll';
import { Chart, LineController, LineElement, PointElement, LinearScale, CategoryScale, Filler, Tooltip as ChartTooltip, Legend } from 'chart.js';
import { useDashboardStore } from '@/stores/dashboard';
import { RealtimeChart } from '@/components/RealtimeChart';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { getStatsHistory } from '@/api';
import type { StatsHistoryPoint } from '@/types';
import { DASHBOARD_LOCALE } from '@/utils/format';
import { OpenIssuesCard } from './OpenIssuesCard';
import { HealthCard } from './HealthCard';
import { UnhandledJobTypesLine } from './UnhandledJobTypesLine';
import { Loader } from 'lucide-react';

function padHistory(data: StatsHistoryPoint[], hours: number) {
  const now = new Date();
  now.setMinutes(0, 0, 0);
  const dataMap = new Map(data.map(d => [new Date(d.hour).getTime(), d]));

  if (hours <= 24) {
    const result = [];
    for (let i = hours - 1; i >= 0; i--) {
      const hourDate = new Date(now.getTime() - i * 3600000);
      const point = dataMap.get(hourDate.getTime());
      result.push({
        label: hourDate.toLocaleTimeString(DASHBOARD_LOCALE, { hour: '2-digit', minute: '2-digit', hour12: false }),
        succeeded: point?.succeeded ?? 0,
        failed: point?.failed ?? 0,
      });
    }
    return result;
  }

  // Aggregate into daily totals
  const days = Math.ceil(hours / 24);
  const result = [];
  for (let d = days - 1; d >= 0; d--) {
    const dayStart = new Date(now.getTime() - d * 86400000);
    dayStart.setHours(0, 0, 0, 0);
    let succeeded = 0;
    let failed = 0;
    for (let h = 0; h < 24; h++) {
      const hourKey = new Date(dayStart.getTime() + h * 3600000).getTime();
      const point = dataMap.get(hourKey);
      if (point) {
        succeeded += point.succeeded;
        failed += point.failed;
      }
    }
    result.push({
      label: `${dayStart.toLocaleDateString(DASHBOARD_LOCALE, { weekday: 'short' })} ${String(dayStart.getDate()).padStart(2, '0')}.${String(dayStart.getMonth() + 1).padStart(2, '0')}`,
      succeeded,
      failed,
    });
  }
  return result;
}

export default function DashboardPage() {
  const stats = useDashboardStore((x) => x.stats);

  // Historical graph — hourly data
  const [history, setHistory] = useState<StatsHistoryPoint[]>([]);
  const [historyHours, setHistoryHours] = useState(24);

  const fetchHistory = useCallback(() => {
    getStatsHistory(historyHours).then(setHistory).catch(() => {});
  }, [historyHours]);

  useEffect(() => { fetchHistory(); }, [fetchHistory]);
  useLivePoll(fetchHistory, true, 60_000);

  const showHistory = (hours: number) => {
    setHistoryHours(hours);
    getStatsHistory(hours).then(setHistory).catch(() => {});
  };

  return (
    <div>
      <h1 className="text-2xl font-bold mb-6">Dashboard</h1>
      <UnhandledJobTypesLine types={stats?.unhandledJobTypes} />
      {/* What is broken or unhealthy right now, ahead of the charts. Each card owns its own reads and
          its own failure, so neither waits on the statistics feed below nor can take the charts down
          with it. */}
      <div className="grid grid-cols-1 lg:grid-cols-3 gap-4 mb-8">
        <OpenIssuesCard className="lg:col-span-2" />
        <HealthCard />
      </div>

      {stats ? <Charts history={history} historyHours={historyHours} onHistoryHours={showHistory} /> : (
        <div className="flex items-center gap-2 text-muted-foreground">
          <Loader className="h-4 w-4 animate-spin" />
          <span>Connecting to Warp...</span>
        </div>
      )}
    </div>
  );
}

function Charts({ history, historyHours, onHistoryHours }: {
  history: StatsHistoryPoint[];
  historyHours: number;
  onHistoryHours: (hours: number) => void;
}) {
  // Memoized: a new array each render would redraw the history chart on every live-stats update,
  // for data that changes once a minute.
  const padded = useMemo(() => padHistory(history, historyHours), [history, historyHours]);

  return (
    <>
      {/* Realtime Graph */}
      <Card className="mb-8">
        <CardHeader className="pb-2"><CardTitle className="text-sm">Realtime — last 60 seconds</CardTitle></CardHeader>
        <CardContent>
          <RealtimeChart height={200} />
        </CardContent>
      </Card>

      {/* Historical Graph */}
      <Card>
        <CardHeader className="pb-2">
          <div className="flex items-center justify-between">
            <CardTitle className="text-sm">History</CardTitle>
            <div className="flex gap-1">
              {[
                { label: '24h', hours: 24 },
                { label: '7d', hours: 168 },
              ].map(({ label, hours }) => (
                <button
                  key={label}
                  onClick={() => onHistoryHours(hours)}
                  className={`px-2 py-0.5 text-xs rounded-md transition-colors ${
                    historyHours === hours
                      ? 'bg-primary text-primary-foreground'
                      : 'text-muted-foreground hover:bg-accent'
                  }`}
                >
                  {label}
                </button>
              ))}
            </div>
          </div>
        </CardHeader>
        <CardContent>
          <HistoryChart data={padded} />
        </CardContent>
      </Card>
    </>
  );
}

Chart.register(LineController, LineElement, PointElement, LinearScale, CategoryScale, Filler, ChartTooltip, Legend);

function HistoryChart({ data }: { data: { label: string; succeeded: number; failed: number }[] }) {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const chartRef = useRef<Chart | null>(null);

  // Create chart once
  useEffect(() => {
    if (!canvasRef.current) return;

    const isDark = document.documentElement.classList.contains('dark');
    const gridColor = isDark ? 'rgba(255,255,255,0.08)' : 'rgba(0,0,0,0.08)';
    const textColor = isDark ? '#888' : '#666';

    chartRef.current = new Chart(canvasRef.current, {
      type: 'line',
      data: { labels: [], datasets: [
        { label: 'Succeeded', data: [], borderColor: '#22c55e', backgroundColor: 'rgba(34, 197, 94, 0.15)', borderWidth: 2, fill: true, pointRadius: 0, pointHitRadius: 10, tension: 0.3 },
        { label: 'Failed', data: [], borderColor: '#ef4444', backgroundColor: 'rgba(239, 68, 68, 0.15)', borderWidth: 2, fill: true, pointRadius: 0, pointHitRadius: 10, tension: 0.3 },
      ]},
      options: {
        responsive: true,
        maintainAspectRatio: false,
        animation: false,
        interaction: { mode: 'index', intersect: false },
        scales: {
          x: { ticks: { color: textColor, font: { size: 10 }, maxRotation: 0, autoSkip: true, maxTicksLimit: 24 }, grid: { color: gridColor } },
          y: { beginAtZero: true, ticks: { color: textColor, font: { size: 10 }, precision: 0 }, grid: { color: gridColor } },
        },
        plugins: {
          legend: { display: false },
          tooltip: {
            backgroundColor: isDark ? '#1f1f23' : '#fff',
            titleColor: isDark ? '#e4e4e7' : '#18181b',
            bodyColor: isDark ? '#a1a1aa' : '#52525b',
            borderColor: isDark ? '#27272a' : '#e4e4e7',
            borderWidth: 1,
          },
        },
      },
    });

    return () => { chartRef.current?.destroy(); chartRef.current = null; };
  }, []);

  // Update data in-place
  useEffect(() => {
    if (!chartRef.current) return;
    chartRef.current.data.labels = data.map(d => d.label);
    chartRef.current.data.datasets[0].data = data.map(d => d.succeeded);
    chartRef.current.data.datasets[1].data = data.map(d => d.failed);
    chartRef.current.update();
  }, [data]);

  return (
    <div style={{ height: 200 }}>
      <canvas ref={canvasRef} />
    </div>
  );
}
