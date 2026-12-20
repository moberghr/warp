import { useState } from 'react';
import { Link } from 'react-router-dom';
import { useInfiniteQuery } from '@tanstack/react-query';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { Button } from '@/components/ui/button';
import { RelativeTime } from '@/components/RelativeTime';
import { StateBadge } from '@/components/StateBadge';
import { formatBrokerWait } from '@/lib/bridge';
import { shortId, shortType } from '@/utils/format';
import type { BridgeQueue } from '@/types/bridges';
import type { State } from '@/types';
import * as api from '@/api';
import { queryKeys } from '@/lib/queryClient';

const PAGE_SIZE = 25;

type Direction = 'received' | 'sent';

// A queue's recent messages (#441), in the directions the application uses it: what its listeners received (the inbox
// rows written with each job) and what its bridges sent (rows written in batches off the send job). One direction is
// one list; both get a tab each, since the two lists answer different questions (which job a message became, and which
// job sent it) and have different columns.
export function RecentMessagesCard({ queue }: { queue: BridgeQueue }) {
  const receives = queue.listeners.length > 0;
  const sends = queue.sentTo;
  const [tab, setTab] = useState<Direction>(receives ? 'received' : 'sent');

  if (!receives && !sends) return null;

  return (
    <Card>
      <CardHeader className="pb-2">
        <div className="flex items-center gap-3">
          <CardTitle className="text-sm">{receives && sends ? 'Recent messages' : receives ? 'Received messages' : 'Sent messages'}</CardTitle>
          {receives && sends && (
            <div className="inline-flex rounded-md border text-xs" role="tablist" aria-label="Direction">
              {(['received', 'sent'] as const).map((x) => (
                <button
                  key={x}
                  type="button"
                  role="tab"
                  aria-selected={tab === x}
                  onClick={() => setTab(x)}
                  className={`px-2.5 py-1 ${tab === x ? 'bg-muted font-medium' : 'text-muted-foreground hover:text-foreground'}`}
                >
                  {x === 'received' ? 'Received' : 'Sent'}
                </button>
              ))}
            </div>
          )}
        </div>
      </CardHeader>
      <CardContent className="space-y-3 text-sm">
        {(receives && (!sends || tab === 'received')) ? <ReceivedList queueId={queue.id} /> : <SentList queueId={queue.id} />}
      </CardContent>
    </Card>
  );
}

function ReceivedList({ queueId }: { queueId: string }) {
  const query = useInfiniteQuery({
    queryKey: queryKeys.bridgeReceived(queueId),
    queryFn: ({ pageParam }) => api.getBridgeReceivedMessages(queueId, pageParam, PAGE_SIZE),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next,
  });
  const items = query.data?.pages.flatMap((x) => x.items) ?? [];

  return (
    <>
      <p className="text-xs text-muted-foreground">
        Messages the listeners turned into jobs, newest first, kept for the inbox retention. Duplicates and unmappable
        messages create no job and are not listed: duplicates are counted above, unmappable messages are under{' '}
        <Link to="/issues?source=bridge" className="text-primary hover:underline">Issues</Link>.
      </p>
      <ListState isLoading={query.isLoading} isError={query.isError} empty={items.length === 0} emptyText="No message received within the inbox retention." />
      {items.length > 0 && (
        <MessageTable
          testId="recent-messages"
          headers={['Received', 'Type', 'Job', 'Waited at the broker', 'Message id']}
          rows={items.map((x) => ({
            at: x.receivedAt,
            typeName: x.typeName,
            jobId: x.jobId,
            jobState: x.jobState,
            jobType: x.jobType,
            duration: x.waitMs,
            messageId: x.messageId,
          }))}
        />
      )}
      <LoadMore {...query} />
    </>
  );
}

function SentList({ queueId }: { queueId: string }) {
  const query = useInfiniteQuery({
    queryKey: queryKeys.bridgeSent(queueId),
    queryFn: ({ pageParam }) => api.getBridgeSentMessages(queueId, pageParam, PAGE_SIZE),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next,
  });
  const items = query.data?.pages.flatMap((x) => x.items) ?? [];

  return (
    <>
      <p data-testid="sent-messages-note" className="text-xs text-muted-foreground">
        Messages this application's send jobs delivered, newest first, kept for a day by default. Best effort: they are
        written in batches after the send, so a crash can drop the last few seconds. A failed send is not listed: it is
        its job's failure, under Jobs and Issues.
      </p>
      <ListState isLoading={query.isLoading} isError={query.isError} empty={items.length === 0} emptyText="No message sent within the retention." />
      {items.length > 0 && (
        <MessageTable
          testId="sent-messages"
          headers={['Sent', 'Type', 'Sent by job', 'Send took', 'Message id']}
          rows={items.map((x) => ({
            at: x.sentAt,
            typeName: x.typeName,
            jobId: x.jobId,
            jobState: x.jobState,
            jobType: x.jobType,
            duration: x.sendMs,
            messageId: x.messageId,
          }))}
        />
      )}
      <LoadMore {...query} />
    </>
  );
}

interface Row {
  at: string;
  typeName: string | null;
  jobId: string | null;
  jobState: State | null;
  jobType: string | null;
  duration: number | null;
  messageId: string | null;
}

function MessageTable({ testId, headers, rows }: { testId: string; headers: string[]; rows: Row[] }) {
  return (
    <div className="overflow-x-auto">
      <table className="w-full text-sm" data-testid={testId}>
        <thead>
          <tr className="text-left text-xs text-muted-foreground border-b">
            {headers.map((x, i) => <th key={x} className={`py-2 font-medium ${i < headers.length - 1 ? 'pr-4' : ''}`}>{x}</th>)}
          </tr>
        </thead>
        <tbody>
          {rows.map((x, i) => (
            <tr key={`${x.jobId ?? x.messageId ?? ''}-${i}`} className="border-b last:border-0">
              <td className="py-2 pr-4 whitespace-nowrap"><RelativeTime date={x.at} /></td>
              <td className="py-2 pr-4">{x.typeName ?? '—'}</td>
              <td className="py-2 pr-4 whitespace-nowrap">
                {x.jobId ? (
                  <span className="inline-flex items-center gap-2">
                    {/* The job's type, not a short id: ids are time-ordered, so their first characters repeat. */}
                    <Link to={`/detail/${x.jobId}`} className="text-primary hover:underline" title={x.jobId}>
                      {x.jobType ? shortType(x.jobType) : shortId(x.jobId)}
                    </Link>
                    {x.jobState != null
                      ? <StateBadge state={x.jobState} />
                      : <span className="text-xs text-muted-foreground">cleaned up</span>}
                  </span>
                ) : '—'}
              </td>
              <td className="py-2 pr-4 tabular-nums">{x.duration != null ? formatBrokerWait(x.duration) : '—'}</td>
              <td className="py-2 font-mono text-xs break-all">{x.messageId ?? '—'}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function ListState({ isLoading, isError, empty, emptyText }: { isLoading: boolean; isError: boolean; empty: boolean; emptyText: string }) {
  if (isError) return <p className="text-destructive">Unable to load the messages.</p>;
  if (isLoading) return <p className="text-muted-foreground">Loading…</p>;
  if (empty) return <p className="text-muted-foreground">{emptyText}</p>;
  return null;
}

function LoadMore({ hasNextPage, isFetchingNextPage, fetchNextPage }: { hasNextPage: boolean; isFetchingNextPage: boolean; fetchNextPage: () => unknown }) {
  if (!hasNextPage) return null;
  return (
    <Button variant="outline" size="sm" onClick={() => void fetchNextPage()} disabled={isFetchingNextPage}>
      {isFetchingNextPage ? 'Loading…' : 'Load more'}
    </Button>
  );
}
