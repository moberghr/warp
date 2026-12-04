import { Link } from 'react-router-dom';
import { useInfiniteQuery } from '@tanstack/react-query';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { Button } from '@/components/ui/button';
import { RelativeTime } from '@/components/RelativeTime';
import { StateBadge } from '@/components/StateBadge';
import { formatBrokerWait } from '@/lib/bridge';
import { shortId, shortType } from '@/utils/format';
import type { BridgeQueue } from '@/types/bridges';
import * as api from '@/api';

const PAGE_SIZE = 25;

// The messages a queue's listeners received, newest first, from the inbox rows written with each job (#441). A
// send-only queue has none: what it sent are send jobs. Duplicates and unmappable messages make no row, so the card
// says where those are counted instead.
export function RecentMessagesCard({ queue }: { queue: BridgeQueue }) {
  const receives = queue.listeners.length > 0;
  const { data, isLoading, isError, fetchNextPage, hasNextPage, isFetchingNextPage } = useInfiniteQuery({
    queryKey: ['bridges', 'queue', queue.id, 'messages'] as const,
    queryFn: ({ pageParam }) => api.getBridgeReceivedMessages(queue.id, pageParam, PAGE_SIZE),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next,
    enabled: receives,
  });

  const items = data?.pages.flatMap((x) => x.items) ?? [];

  return (
    <Card>
      <CardHeader className="pb-2"><CardTitle className="text-sm">Recent messages</CardTitle></CardHeader>
      <CardContent className="space-y-3 text-sm">
        {!receives ? (
          <p data-testid="recent-messages-send-only" className="text-muted-foreground">
            This application only sends to this queue. Each sent message is a send job: find them under{' '}
            <Link to="/jobs/completed" className="text-primary hover:underline">Jobs</Link>.
          </p>
        ) : (
          <>
            <p className="text-xs text-muted-foreground">
              Messages the listeners turned into jobs, newest first, kept for the inbox retention. Duplicates and unmappable
              messages create no job and are not listed: duplicates are counted above, unmappable messages are under{' '}
              <Link to="/issues?source=bridge" className="text-primary hover:underline">Issues</Link>.
            </p>
            {isError && <p className="text-destructive">Unable to load the messages.</p>}
            {isLoading && <p className="text-muted-foreground">Loading…</p>}
            {!isLoading && !isError && items.length === 0 && (
              <p className="text-muted-foreground">No message received within the inbox retention.</p>
            )}
            {items.length > 0 && (
              <div className="overflow-x-auto">
                <table className="w-full text-sm" data-testid="recent-messages">
                  <thead>
                    <tr className="text-left text-xs text-muted-foreground border-b">
                      <th className="py-2 pr-4 font-medium">Received</th>
                      <th className="py-2 pr-4 font-medium">Type</th>
                      <th className="py-2 pr-4 font-medium">Job</th>
                      <th className="py-2 pr-4 font-medium">Waited at the broker</th>
                      <th className="py-2 font-medium">Message id</th>
                    </tr>
                  </thead>
                  <tbody>
                    {items.map((x, i) => (
                      <tr key={`${x.jobId ?? x.messageId ?? ''}-${i}`} className="border-b last:border-0">
                        <td className="py-2 pr-4 whitespace-nowrap"><RelativeTime date={x.receivedAt} /></td>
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
                        <td className="py-2 pr-4 tabular-nums">{x.waitMs != null ? formatBrokerWait(x.waitMs) : '—'}</td>
                        <td className="py-2 font-mono text-xs break-all">{x.messageId ?? '—'}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
            {hasNextPage && (
              <Button variant="outline" size="sm" onClick={() => void fetchNextPage()} disabled={isFetchingNextPage}>
                {isFetchingNextPage ? 'Loading…' : 'Load more'}
              </Button>
            )}
          </>
        )}
      </CardContent>
    </Card>
  );
}
