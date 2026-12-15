import { describe, expect, it } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import type { ColumnDef } from '@tanstack/react-table';
import { DataTable, type DataTablePagination } from './DataTable';

interface Item {
  id: string;
  name: string;
}

const columns: ColumnDef<Item>[] = [
  { accessorKey: 'id', header: 'ID' },
  { accessorKey: 'name', header: 'Name', meta: { cellClassName: 'text-right', skeleton: <span data-testid="name-skeleton" /> } },
  { id: 'actions', header: 'Actions', cell: () => <button type="button">Requeue</button> },
];

const items: Item[] = [
  { id: 'a', name: 'Alpha' },
  { id: 'b', name: 'Beta' },
];

const paging = (overrides: Partial<DataTablePagination> = {}): DataTablePagination => ({
  page: 0,
  pageSize: 10,
  pageCount: 0,
  onPageChange: () => {},
  onPageSizeChange: () => {},
  ...overrides,
});

const skeletonRows = (container: HTMLElement) => container.querySelectorAll('[data-slot="table-skeleton-row"]');
const body = (container: HTMLElement) => container.querySelector('tbody') as HTMLElement;

describe('DataTable loading mode', () => {
  it('keeps the header and fills the body with a page of skeleton rows', () => {
    const { container } = render(<DataTable columns={columns} data={undefined} isLoading pagination={paging()} />);

    expect(screen.getAllByRole('columnheader').map((x) => x.textContent)).toEqual(['ID', 'Name', 'Actions']);
    expect(skeletonRows(container)).toHaveLength(10);
    expect(body(container).querySelectorAll('tr')).toHaveLength(10);
    expect(screen.queryByText('No results.')).toBeNull();
  });

  it('gives every skeleton row a cell per column, with the column\'s own skeleton and cell class', () => {
    const { container } = render(<DataTable columns={columns} data={undefined} isLoading pagination={paging({ pageSize: 2 })} />);

    for (const row of skeletonRows(container)) {
      const cells = row.querySelectorAll('td');

      expect(cells).toHaveLength(3);
      // No skeleton of its own: the default bar.
      expect(cells[0].querySelector('[data-slot="skeleton"]')).not.toBeNull();
      expect(within(cells[1] as HTMLElement).getByTestId('name-skeleton')).toBeTruthy();
      expect(cells[1].className).toContain('text-right');
    }
  });

  it.each<[string, Partial<DataTablePagination>, number]>([
    ['what is left on the last page', { page: 2, pageSize: 10, totalCount: 23 }, 3],
    ['the whole of a short list', { page: 0, pageSize: 10, totalCount: 4 }, 4],
    ['one row for an empty list', { page: 0, pageSize: 10, totalCount: 0 }, 1],
    ['one row for a page beyond the end', { page: 9, pageSize: 10, totalCount: 23 }, 1],
    ['a full page when the total is unknown', { page: 1, pageSize: 20, totalCount: undefined }, 20],
  ])('renders %s', (_, pagination, expected) => {
    const { container } = render(<DataTable columns={columns} data={undefined} isLoading pagination={paging(pagination)} />);

    expect(skeletonRows(container)).toHaveLength(expected);
  });

  it('takes the row count from skeletonRows, and has a default for a table without pagination', () => {
    const explicit = render(<DataTable columns={columns} data={undefined} isLoading skeletonRows={7} pagination={paging()} />);
    expect(skeletonRows(explicit.container)).toHaveLength(7);
    explicit.unmount();

    const unpaged = render(<DataTable columns={columns} data={undefined} isLoading />);
    expect(skeletonRows(unpaged.container)).toHaveLength(5);
  });

  it('marks the table busy, announces the load and hides the skeleton rows from assistive technology', () => {
    const { container } = render(<DataTable columns={columns} data={undefined} isLoading pagination={paging()} />);

    expect(screen.getByRole('table').getAttribute('aria-busy')).toBe('true');
    expect(screen.getByRole('status').textContent).toBe('Loading…');
    for (const row of skeletonRows(container)) {
      expect(row.getAttribute('aria-hidden')).toBe('true');
    }
    // Only the header row is left in the accessibility tree.
    expect(screen.getAllByRole('row')).toHaveLength(1);
  });

  it('keeps the pagination controls in place while the page count is unknown', () => {
    render(<DataTable columns={columns} data={undefined} isLoading pagination={paging({ page: 1, onPageSizeChange: undefined })} />);

    expect(screen.getByRole('button', { name: 'Previous page' })).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Next page' }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.queryByText(/^Page /)).toBeNull();
  });

  it('shows rows, not skeletons, when it has rows: a background refresh is invisible', () => {
    const { container } = render(<DataTable columns={columns} data={items} isLoading pagination={paging({ pageCount: 1 })} />);

    expect(skeletonRows(container)).toHaveLength(0);
    expect(screen.getByText('Alpha')).toBeTruthy();
    expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
    expect(screen.getByRole('status').textContent).toBe('');
  });

  it('shows the empty message, not skeletons, once an empty list has loaded', () => {
    const { container } = render(<DataTable columns={columns} data={[]} emptyMessage="Nothing here" pagination={paging()} />);

    expect(skeletonRows(container)).toHaveLength(0);
    expect(screen.getByText('Nothing here')).toBeTruthy();
  });

  it('shows the error, not skeletons, when loading failed', () => {
    const { container } = render(<DataTable columns={columns} data={undefined} isLoading isError errorMessage="Broken" />);

    expect(skeletonRows(container)).toHaveLength(0);
    expect(screen.getByText('Broken')).toBeTruthy();
    expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
  });
});

describe('DataTable stale rows', () => {
  it('keeps the previous rows, dimmed and inert, while the next page loads', () => {
    const { container } = render(<DataTable columns={columns} data={items} isStale pagination={paging({ pageCount: 3 })} />);

    expect(skeletonRows(container)).toHaveLength(0);
    expect(body(container).textContent).toContain('Alpha');
    expect(body(container).hasAttribute('inert')).toBe(true);
    expect(body(container).className).toContain('opacity-50');
    expect(screen.getByRole('table').getAttribute('aria-busy')).toBe('true');
    expect(screen.getByRole('status').textContent).toBe('Loading…');
    // The header and the pagination stay live.
    expect(container.querySelector('thead')?.hasAttribute('inert')).toBe(false);
    expect(screen.getByText('Page 1 of 3')).toBeTruthy();
  });

  it('is an ordinary table again once the page has arrived', () => {
    const view = render(<DataTable columns={columns} data={items} isStale pagination={paging({ pageCount: 3 })} />);
    view.rerender(<DataTable columns={columns} data={items} pagination={paging({ pageCount: 3 })} />);

    expect(body(view.container).hasAttribute('inert')).toBe(false);
    expect(body(view.container).className).not.toContain('opacity-50');
    expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
    expect(screen.getByRole('status').textContent).toBe('');
  });
});
