import { useQuery } from '@tanstack/react-query';
import * as api from '@/api';
import { queryKeys } from '@/lib/queryClient';

export function useSagasList(
  page: number,
  pageSize: number,
  type: string | undefined,
  correlationKey: string | undefined,
) {
  return useQuery({
    queryKey: queryKeys.sagaList(type, correlationKey, page, pageSize),
    queryFn: () => api.listSagas(page, pageSize, type, correlationKey),
  });
}

export function useSagaTypes() {
  return useQuery({
    queryKey: queryKeys.sagaTypes,
    queryFn: () => api.getSagaTypes(),
  });
}

export function useSagaStats() {
  return useQuery({
    queryKey: queryKeys.sagaStats,
    queryFn: () => api.getSagaStats(),
  });
}

export function useSagaDetail(id: string | undefined) {
  return useQuery({
    queryKey: queryKeys.sagaDetail(id),
    queryFn: () => api.getSagaById(id!),
    enabled: !!id,
  });
}

export function useSagaActivity(id: string | undefined) {
  return useQuery({
    queryKey: queryKeys.sagaActivity(id),
    queryFn: () => api.getSagaActivity(id!),
    enabled: !!id,
  });
}
