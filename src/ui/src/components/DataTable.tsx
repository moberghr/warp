import type { ReactNode } from 'react';
import {
  flexRender,
  getCoreRowModel,
  useReactTable,
  type ColumnDef,
  type Row,
  type RowData,
} from '@tanstack/react-table';
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '@/components/ui/table';
import { Skeleton } from '@/components/ui/skeleton';
import { Pagination } from '@/components/Pagination';
import { skeletonRowCount } from '@/lib/pagedList';
import { cn } from '@/lib/utils';

// Per-column styling forwarded to the actual <th>/<td>. Setting className via
// columnDef.meta keeps width/alignment hints on the table cell itself, where
// they affect column layout — header/cell render functions cannot reach the
// outer cell element.
//
// `skeleton` is what the column shows in a skeleton row (loading mode). Leave it out for a plain text
// column: the default is one bar on one text line. Give one where the real cell is taller or shaped
// differently (two lines, a badge, buttons), so a skeleton row is as tall as a real one.
declare module '@tanstack/react-table' {
  // eslint-disable-next-line @typescript-eslint/no-unused-vars
  interface ColumnMeta<TData extends RowData, TValue> {
    headerClassName?: string;
    cellClassName?: string;
    skeleton?: ReactNode;
  }
}

export interface DataTablePagination {
  page: number;
  pageSize: number;
  pageCount: number;
  /** Rows in the whole list, when known. Only sizes the skeleton: a short or last page gets as many rows as it will hold. */
  totalCount?: number | null;
  onPageChange: (page: number) => void;
  onPageSizeChange?: (size: number) => void;
}

export interface DataTableProps<TData> {
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  columns: ColumnDef<TData, any>[];
  /** The rows. Undefined while there are none yet, which is the same as an empty list. */
  data: TData[] | undefined;
  /**
   * No rows to show yet. The header and the columns stay and the body holds skeleton rows, as many as the page
   * will have (`skeletonRowCount`), so the table keeps its place and its height. Ignored once there are rows: a
   * background refresh of a page that is on screen never shows skeletons.
   */
  isLoading?: boolean;
  /**
   * The rows belong to the page that is being replaced (React Query's `isPlaceholderData`). They stay, dimmed and
   * inert: a click or a key press cannot reach a row that is about to be swapped for another.
   */
  isStale?: boolean;
  /** Skeleton row count for a table without pagination, or to override the one derived from it. */
  skeletonRows?: number;
  isError?: boolean;
  errorMessage?: string;
  emptyMessage?: string;
  pagination?: DataTablePagination;
  onRowClick?: (row: TData) => void;
  rowClassName?: (row: TData) => string | undefined;
  getRowId?: (row: TData) => string;
}

const NO_ROWS: never[] = [];
const DEFAULT_SKELETON_ROWS = 5;

export function DataTable<TData>({
  columns,
  data: rows,
  isLoading = false,
  isStale = false,
  skeletonRows,
  isError = false,
  errorMessage = 'Failed to load data.',
  emptyMessage = 'No results.',
  pagination,
  onRowClick,
  rowClassName,
  getRowId,
}: DataTableProps<TData>) {
  // A stable empty array: TanStack Table rebuilds its row model whenever `data` changes identity.
  const data = rows ?? (NO_ROWS as TData[]);
  // TanStack Table returns unstable functions the React compiler cannot memoize; it skips this component, as intended.
  // eslint-disable-next-line react-hooks/incompatible-library
  const table = useReactTable({
    data,
    columns,
    getCoreRowModel: getCoreRowModel(),
    manualPagination: true,
    pageCount: pagination?.pageCount ?? -1,
    getRowId: getRowId ? (row) => getRowId(row) : undefined,
  });

  const handleRowClick = (row: Row<TData>) => {
    if (onRowClick) {
      onRowClick(row.original);
    }
  };

  const colSpan = columns.length;
  const showSkeleton = isLoading && !isError && data.length === 0;
  const stale = isStale && !isError && !showSkeleton;
  const busy = showSkeleton || stale;
  const skeletonCount = showSkeleton
    ? Math.max(1, Math.floor(skeletonRows ?? (pagination
      ? skeletonRowCount(pagination.page, pagination.pageSize, pagination.totalCount)
      : DEFAULT_SKELETON_ROWS)))
    : 0;

  return (
    <div className="space-y-2">
      {/* Says what aria-busy only implies. Always mounted, so the text change is what gets announced. */}
      <span role="status" className="sr-only">{busy ? 'Loading…' : ''}</span>
      <div className="rounded-md border">
        <Table aria-busy={busy || undefined}>
          <TableHeader>
            {table.getHeaderGroups().map((headerGroup) => (
              <TableRow key={headerGroup.id}>
                {headerGroup.headers.map((header) => (
                  <TableHead
                    key={header.id}
                    colSpan={header.colSpan}
                    className={header.column.columnDef.meta?.headerClassName}
                  >
                    {header.isPlaceholder
                      ? null
                      : flexRender(header.column.columnDef.header, header.getContext())}
                  </TableHead>
                ))}
              </TableRow>
            ))}
          </TableHeader>
          {/* The dimming waits a moment, so a page that arrives quickly swaps in without a flicker. */}
          <TableBody
            inert={stale}
            className={cn(stale && 'opacity-50 transition-opacity delay-150 duration-200 motion-reduce:transition-none')}
          >
            {isError ? (
              <TableRow>
                <TableCell colSpan={colSpan} className="text-center text-destructive py-8">
                  {errorMessage}
                </TableCell>
              </TableRow>
            ) : showSkeleton ? (
              // Decoration only: hidden from assistive technology, which gets the status line above instead.
              Array.from({ length: skeletonCount }, (_, index) => (
                <TableRow key={index} aria-hidden="true" data-slot="table-skeleton-row" className="hover:bg-transparent">
                  {table.getVisibleLeafColumns().map((column) => (
                    <TableCell key={column.id} className={column.columnDef.meta?.cellClassName}>
                      {column.columnDef.meta?.skeleton ?? <Skeleton className="inline-block h-4 w-24 align-middle" />}
                    </TableCell>
                  ))}
                </TableRow>
              ))
            ) : table.getRowModel().rows.length === 0 ? (
              <TableRow>
                <TableCell colSpan={colSpan} className="text-center text-muted-foreground py-8">
                  {emptyMessage}
                </TableCell>
              </TableRow>
            ) : (
              table.getRowModel().rows.map((row) => (
                <TableRow
                  key={row.id}
                  className={cn(onRowClick && 'cursor-pointer', rowClassName?.(row.original))}
                  onClick={onRowClick ? () => handleRowClick(row) : undefined}
                >
                  {row.getVisibleCells().map((cell) => (
                    <TableCell
                      key={cell.id}
                      className={cell.column.columnDef.meta?.cellClassName}
                    >
                      {flexRender(cell.column.columnDef.cell, cell.getContext())}
                    </TableCell>
                  ))}
                </TableRow>
              ))
            )}
          </TableBody>
        </Table>
      </div>

      {pagination && (
        <Pagination
          page={pagination.page}
          pageCount={pagination.pageCount}
          onPageChange={pagination.onPageChange}
          pageSize={pagination.pageSize}
          onPageSizeChange={pagination.onPageSizeChange}
          isLoading={showSkeleton}
        />
      )}
    </div>
  );
}
