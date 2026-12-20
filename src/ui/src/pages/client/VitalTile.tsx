import { Card, CardContent } from '@/components/ui/card';
import type { ClientVitalStat } from '@/types/client';
import { ClientEventType } from '@/types/client';
import { DASHBOARD_LOCALE } from '@/utils/format';
import { formatClientEventValue } from './clientEventValue';

// Google Core Web Vitals p75 thresholds (ms; CLS unitless): good / needs-improvement / poor.
const THRESHOLDS: Record<string, { good: number; poor: number }> = {
  LCP: { good: 2500, poor: 4000 },
  INP: { good: 200, poor: 500 },
  CLS: { good: 0.1, poor: 0.25 },
  FCP: { good: 1800, poor: 3000 },
  TTFB: { good: 800, poor: 1800 },
};

export function VitalTile({ vital }: { vital: ClientVitalStat }) {
  const t = THRESHOLDS[vital.name];
  const rating = !t ? 'muted' : vital.p75Value <= t.good ? 'good' : vital.p75Value <= t.poor ? 'ni' : 'poor';
  const reading = rating === 'good' ? 'good' : rating === 'ni' ? 'needs improvement' : rating === 'poor' ? 'poor' : null;
  const color = rating === 'good' ? 'text-green-600 dark:text-green-400' : rating === 'ni' ? 'text-amber-600 dark:text-amber-400' : rating === 'poor' ? 'text-destructive' : '';
  const display = formatClientEventValue(ClientEventType.Vital, vital.name, vital.p75Value);

  return (
    <Card>
      <CardContent className="p-3">
        <div className="text-xs text-muted-foreground">{vital.name}</div>
        <div className={`text-xl font-bold tabular-nums ${color}`}>{display}</div>
        <div className="text-xs text-muted-foreground">{vital.sampleCount.toLocaleString(DASHBOARD_LOCALE)} samples{reading && ` · ${reading}`}</div>
      </CardContent>
    </Card>
  );
}
