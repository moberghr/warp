import { describe, it, expect, beforeAll } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { TooltipProvider } from '@/components/ui/tooltip';
import JobListPage from './JobListPage';

// Deleting a job moves it to Deleted, and the server answers a delete of an already deleted job with
// success and no change. So the Deleted list offers Requeue only, per row and for a selection; every
// other list keeps Delete.
beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

function renderList(state: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <TooltipProvider delay={0}>
        <MemoryRouter initialEntries={[`/jobs/${state}`]}>
          <Routes>
            <Route path="/jobs/:state" element={<JobListPage />} />
          </Routes>
        </MemoryRouter>
      </TooltipProvider>
    </QueryClientProvider>,
  );
}

// The first checkbox is the header's select-all; the second is the first row's.
async function selectFirstRow() {
  expect(await screen.findByText(/^\d+ total$/)).toBeTruthy();
  fireEvent.click(screen.getAllByRole('checkbox')[1]);

  expect(await screen.findByText('1 selected')).toBeTruthy();
}

const buttons = (name: string) => screen.queryAllByRole('button', { name });

describe('job list actions', () => {
  it('offers Requeue and no Delete on the deleted list, per row and for a selection', async () => {
    renderList('deleted');
    expect(await screen.findByText(/^\d+ total$/)).toBeTruthy();

    const rows = screen.getAllByRole('checkbox').length - 1;
    expect(rows).toBeGreaterThan(0);
    expect(buttons('Requeue')).toHaveLength(rows);
    expect(buttons('Delete')).toHaveLength(0);

    await selectFirstRow();

    expect(buttons('Requeue')).toHaveLength(rows + 1);
    expect(buttons('Delete')).toHaveLength(0);
    expect(buttons('Clear')).toHaveLength(1);
  });

  it.each(['enqueued', 'scheduled', 'processing', 'completed', 'failed'])('keeps Delete on the %s list, per row and for a selection', async (state) => {
    renderList(state);
    expect(await screen.findByText(/^\d+ total$/)).toBeTruthy();

    const rows = screen.getAllByRole('checkbox').length - 1;
    expect(rows).toBeGreaterThan(0);
    expect(buttons('Requeue')).toHaveLength(rows);
    expect(buttons('Delete')).toHaveLength(rows);

    await selectFirstRow();

    expect(buttons('Requeue')).toHaveLength(rows + 1);
    expect(buttons('Delete')).toHaveLength(rows + 1);
  });

  // The confirmation used to promise a permanent removal, which a delete is not.
  it('says a deleted job moves to Deleted and can be requeued until it expires', async () => {
    renderList('failed');
    expect(await screen.findByText(/^\d+ total$/)).toBeTruthy();

    fireEvent.click(buttons('Delete')[0]);

    const dialog = await screen.findByRole('alertdialog');
    expect(dialog.textContent).toContain('The job will move to Deleted. It can be requeued from there until it expires.');
    expect(dialog.textContent).not.toMatch(/permanently|cannot be undone/);
  });
});
