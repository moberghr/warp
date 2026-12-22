import { Link } from 'react-router-dom';
import { AlertTriangle } from 'lucide-react';
import type { UnhandledJobType, UnhandledJobTypeServer } from '@/types';
import { DASHBOARD_LOCALE, formatDateTimeMinute, shortType } from '@/utils/format';

const problemText: Record<UnhandledJobType['problem'], string> = {
  'type-not-found': 'type not found (renamed or removed?)',
  'no-handler': 'no handler registered',
  'handler-not-found': 'handler class not found (renamed or removed?)',
};

// Each server counted at its own start and never again, so the line says whose count it is and when it was taken.
function serverText(x: UnhandledJobTypeServer): string {
  const version = x.version ? ` ${x.version}` : '';
  const jobs = `${x.jobsAtLeast ? 'at least ' : ''}${x.jobs.toLocaleString(DASHBOARD_LOCALE)} ${x.jobs === 1 ? 'job' : 'jobs'}`;

  return `not handled by server ${x.server}${version} (${jobs} when it started, ${formatDateTimeMinute(x.checkedAt)})`;
}

// Only a job type's full stored name finds its jobs: a handler class, a cut name or a message type gets no link.
function linksToJobs(x: UnhandledJobType): boolean {
  return x.problem !== 'handler-not-found' && !x.nameCut && x.kind !== 'message';
}

// Job types that registered servers found unfinished jobs of at their start and cannot run (#558). A server that
// claims one fails it. Nothing is shown when every type is handled.
export function UnhandledJobTypesLine({ types }: { types: UnhandledJobType[] | undefined }) {
  if (!types?.length) {
    return null;
  }

  return (
    <div role="alert" className="mb-6 rounded-md border border-amber-500/40 bg-amber-500/10 px-4 py-3 text-sm">
      <div className="flex items-center gap-2 font-medium">
        <AlertTriangle className="h-4 w-4 text-amber-600" />
        {types.length === 1 ? '1 job type has' : `${types.length} job types have`} unfinished jobs a server cannot run; a
        server that claims one fails it
      </div>
      <ul className="mt-2 space-y-1">
        {types.map((x) => (
          <li key={`${x.kind ?? 'job'}:${x.problem}:${x.name}`}>
            {linksToJobs(x)
              ? <Link to={`/jobs/by-type/${encodeURIComponent(x.name)}`} className="font-mono hover:underline">{shortType(x.name)}</Link>
              : <span className="font-mono">{shortType(x.name)}{x.nameCut ? '…' : ''}</span>}
            {x.kind === 'message' ? ' (message)' : ''}
            {' — '}
            {problemText[x.problem]}: {x.servers.map(serverText).join('; ')}
          </li>
        ))}
      </ul>
    </div>
  );
}
