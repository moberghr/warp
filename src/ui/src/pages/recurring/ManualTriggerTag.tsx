import { Badge } from '@/components/ui/badge';
import { Hint } from '@/components/ui/tooltip';

// Marks a run that someone started with Trigger (the dashboard button, the API or application code)
// rather than the cron schedule. One component for the list and the detail page, so the two can
// never word it differently.
export function ManualTriggerTag() {
  return (
    <Hint text="Triggered manually, not by the schedule">
      <Badge variant="outline" className="text-xs text-muted-foreground">Manual</Badge>
    </Hint>
  );
}
