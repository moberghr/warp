import { useQuery } from '@tanstack/react-query';
import * as api from '@/api';
import { queryKeys } from '@/lib/queryClient';

// A service's state moves on the heartbeat (5 s by default) and its 30 s lease, so reading it more
// often than this shows nothing new.
export const SERVICES_POLL_MS = 5_000;

export function useBackgroundServices() {
  return useQuery({
    queryKey: queryKeys.backgroundServices,
    queryFn: () => api.getBackgroundServices(),
    refetchInterval: SERVICES_POLL_MS,
  });
}

export function useBackgroundServiceDetail(name: string | undefined) {
  return useQuery({
    queryKey: queryKeys.backgroundService(name),
    queryFn: () => api.getBackgroundService(name!),
    enabled: !!name,
    refetchInterval: SERVICES_POLL_MS,
  });
}
