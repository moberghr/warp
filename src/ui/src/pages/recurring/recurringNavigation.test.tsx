import { describe, it, expect, beforeAll, beforeEach, afterEach, vi } from 'vitest';
import { act, render, screen, within, fireEvent, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import { AxiosError, type AxiosAdapter, type AxiosResponse, type InternalAxiosRequestConfig } from 'axios';
import { toast } from 'sonner';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import * as data from '@/demo/data';
import { recurringJobs } from '@/demo/data';
import { absoluteLabel } from '@/utils/format';
import RecurringPage from './RecurringPage';
import RecurringDetailPage from './RecurringDetailPage';

// Rendering coverage for the recurring surfaces, driven against the demo mock adapter. Proves the
// behaviours the pages promise: the recurring instants render to the MINUTE, a disabled definition
// hides its next execution but KEEPS its last one, the last run is reachable from the list — except
// when its job row has been cleaned up, where it must not be a link — and the Last Execution time is
// the same run as the Last Result, a manual trigger included.
beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

// The cron-display preference persists, so one test's flip would otherwise decide the next test's
// starting state — order-dependent and invisible until someone reorders the file.
beforeEach(() => {
  localStorage.removeItem('warp:cronDisplay');
});

function renderAt(path: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/recurring" element={<RecurringPage />} />
          <Route path="/recurring/:id" element={<RecurringDetailPage />} />
          <Route path="/detail/:id" element={<div>job-detail-stub</div>} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

async function rowFor(name: string) {
  const cell = await screen.findByText(name);

  return cell.closest('tr') as HTMLTableRowElement;
}

// Testing-library matches an element's OWN text nodes, so this is the absolute stamp alone —
// RelativeTime keeps the "(x ago)" suffix in a child span. Anchored, so any seconds fail the match.
const minuteShape = /^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$/;

// Relative labels are LOCALE-dependent (luxon's toRelative renders "za 9 minuta" on a Croatian
// machine) and drift while the test runs, so never assert their wording. Assert the structure
// instead: the cell holds a relative label, and the exact instant is one hover away.
const CellIndex = { nextExecution: 4, lastExecution: 5 } as const;

function cell(row: HTMLElement, index: number) {
  return row.querySelectorAll('td')[index] as HTMLElement;
}

// Tooltips are Base UI popups now, not native title attributes, so a description is only in the
// DOM while its trigger is hovered.
function hover(el: HTMLElement) {
  fireEvent.pointerEnter(el);
  fireEvent.mouseOver(el);
  fireEvent.focus(el);
}

// Detail routes key on the URL-safe base64 of the definition NAME (mirrors UrlSafeId).
function encode(name: string) {
  return btoa(name).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

const inProgress = 'A run of this recurring job is still in progress.';

// The demo data, except that every trigger is refused the way the server refuses one while a run is alive.
const refusingTriggers = (): AxiosAdapter => {
  const demo = createDemoAdapter(false);

  return (config: InternalAxiosRequestConfig) => {
    if (config.method === 'post' && /\/trigger$/.test(config.url ?? '')) {
      const response = { status: 409, statusText: 'Conflict', headers: {}, config, data: { status: 409, detail: inProgress } } as AxiosResponse;

      return Promise.reject(new AxiosError('Request failed with status code 409', 'ERR_BAD_REQUEST', config, null, response));
    }

    return demo(config);
  };
};

// The demo data, except that one call fails the way a server error does.
const failing = (method: string, path: RegExp): AxiosAdapter => {
  const demo = createDemoAdapter(false);

  return (config: InternalAxiosRequestConfig) => {
    if (config.method === method && path.test(config.url ?? '')) {
      const response = { status: 500, statusText: 'Internal Server Error', headers: {}, config, data: {} } as AxiosResponse;

      return Promise.reject(new AxiosError('Request failed with status code 500', 'ERR_BAD_RESPONSE', config, null, response));
    }

    return demo(config);
  };
};

describe('recurring list', () => {
  afterEach(() => {
    api.defaults.adapter = createDemoAdapter(false);
    vi.restoreAllMocks();
  });

  it('shows the server\'s reason when a trigger is refused while a run is in progress, and keeps the button', async () => {
    const error = vi.spyOn(toast, 'error').mockImplementation(() => 0);
    api.defaults.adapter = refusingTriggers();
    renderAt('/recurring');

    const row = await rowFor('Morning Briefing');
    fireEvent.click(within(row).getByRole('button', { name: 'Trigger' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Trigger' }));

    await waitFor(() => expect(error).toHaveBeenCalledWith(inProgress));
    expect((within(row).getByRole('button', { name: 'Trigger' }) as HTMLButtonElement).disabled).toBe(false);
  });

  // #475: the page used to be a bare "Loading..." line until the list answered.
  it('keeps its columns and shows skeleton rows while the list loads', async () => {
    const { container } = renderAt('/recurring');
    const skeletonRows = () => container.querySelectorAll('[data-slot="table-skeleton-row"]');

    expect(screen.getAllByRole('columnheader').map((x) => x.textContent)).toContain('Next Execution');
    expect(skeletonRows().length).toBeGreaterThan(0);
    expect(screen.getByRole('table').getAttribute('aria-busy')).toBe('true');
    expect(screen.queryByText('Loading...')).toBeNull();

    await screen.findByText('Daily Report');

    expect(skeletonRows()).toHaveLength(0);
    expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
  });

  it('keeps the previous page, dimmed and inert, until the next page arrives', async () => {
    const demo = createDemoAdapter(false);
    // Twelve definitions, so a page of ten has a second page.
    const many = Array.from({ length: 12 }, (_, i) => ({
      ...data.recurringJobs[i % data.recurringJobs.length],
      id: i + 1,
      name: `Recurring ${i + 1}`,
    }));
    let held: (() => void)[] = [];
    let holding = false;
    localStorage.setItem('warp:pageSize', '10');
    api.defaults.adapter = (config) => {
      if (!/\/recurring$/.test(config.url ?? '')) {
        return demo(config);
      }

      const { page = 0, pageSize = 20 } = (config.params ?? {}) as { page?: number; pageSize?: number };
      const answer = (): AxiosResponse => ({ data: data.paginate(many, page, pageSize), status: 200, statusText: 'OK', headers: {}, config });

      return holding
        ? new Promise<AxiosResponse>((resolve) => held.push(() => resolve(answer())))
        : Promise.resolve(answer());
    };

    try {
      const { container } = renderAt('/recurring');
      const tbody = () => container.querySelector('tbody') as HTMLElement;
      const names = () => [...tbody().querySelectorAll('tr')].map((x) => x.querySelector('a')?.textContent);
      await screen.findByText('Recurring 1');

      holding = true;
      fireEvent.click(screen.getByRole('button', { name: 'Next page' }));

      await waitFor(() => expect(tbody().hasAttribute('inert')).toBe(true));
      expect(names()).toContain('Recurring 10');
      expect(names()).not.toContain('Recurring 11');
      expect(container.querySelectorAll('[data-slot="table-skeleton-row"]')).toHaveLength(0);
      expect(tbody().className).toContain('opacity-50');
      expect(screen.getByRole('table').getAttribute('aria-busy')).toBe('true');

      holding = false;
      await act(async () => {
        held.forEach((x) => x());
        held = [];
        await Promise.resolve();
      });

      await screen.findByText('Recurring 11');
      expect(names()).not.toContain('Recurring 1');
      expect(tbody().hasAttribute('inert')).toBe(false);
      expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
    } finally {
      api.defaults.adapter = demo;
      localStorage.removeItem('warp:pageSize');
    }
  });

  it('shows next/last execution as relative text, with the exact instant on hover', async () => {
    renderAt('/recurring');

    // 'Inventory Sync' is enabled with both a next and a last execution in the fixtures.
    const row = await rowFor('Inventory Sync');

    // "when, roughly?" is the answer in the cell; no timestamp is on screen until hovered.
    const next = cell(row, CellIndex.nextExecution);
    expect(next.textContent).not.toMatch(minuteShape);
    expect(within(row).queryByText(minuteShape)).toBeNull();

    // The hovered stamp is minute-precision — the anchored shape rejects a seconds component.
    hover(next.querySelector('[data-slot="tooltip-trigger"]') as HTMLElement);
    expect(await screen.findByText(minuteShape)).toBeTruthy();
  });

  it('shows the schedule in plain English by default, with the raw cron on hover', async () => {
    renderAt('/recurring');

    const row = await rowFor('Inventory Sync');

    // The reading is the cell; the expression is a hover away.
    expect(within(row).getByText('Every 15 minutes')).toBeTruthy();
    expect(within(row).queryByText('*/15 * * * *')).toBeNull();

    hover(within(row).getByText('Every 15 minutes'));
    expect(await screen.findByText('*/15 * * * *')).toBeTruthy();
  });

  it('names the time zone in the reading, with the end in the hint', async () => {
    renderAt('/recurring');

    const row = await rowFor('Morning Briefing');
    const reading = within(row).getByText('At 09:00 AM, Monday through Friday (Europe/Zagreb)');

    hover(reading);
    expect(await screen.findByText(/^Ends: until \d{4}-\d{2}-\d{2} \d{2}:\d{2}$/)).toBeTruthy();
  });

  it('a definition that reached its run limit reads Ended, with the reason on hover', async () => {
    renderAt('/recurring');

    const row = await rowFor('Migration Backfill');
    const next = cell(row, CellIndex.nextExecution);

    expect(within(next).getByText('Ended')).toBeTruthy();
    expect(within(row).getAllByText('Ended')).toHaveLength(2);
    expect(within(row).queryByText('Enabled')).toBeNull();

    hover(within(next).getByText('Ended'));
    expect((await screen.findAllByText('Ended after 3 of 3 runs')).length).toBeGreaterThan(0);
  });

  it('the column header switches which half is shown, and the header names it', async () => {
    renderAt('/recurring');

    // Header labels what the cell currently holds, so it can never label the wrong one.
    const header = await screen.findByRole('button', { name: /Schedule/ });
    fireEvent.click(header);

    const row = await rowFor('Inventory Sync');

    expect(within(row).getByText('*/15 * * * *')).toBeTruthy();
    expect(within(row).queryByText('Every 15 minutes')).toBeNull();
    expect(screen.getByRole('button', { name: /Cron/ })).toBeTruthy();

    // Flipped, the reading becomes the hint — neither half is ever unreachable.
    hover(within(row).getByText('*/15 * * * *'));
    expect(await screen.findByText('Every 15 minutes')).toBeTruthy();
  });

  it('a reading too long for the column truncates, with the full text in the hint', async () => {
    renderAt('/recurring');

    // 'Business Hours Sync' is the verbose fixture: its reading is far wider than the column.
    const row = await rowFor('Business Hours Sync');
    const trigger = cell(row, 1).querySelector('[data-slot="tooltip-trigger"]') as HTMLElement;

    // truncate is what ellipsizes it; the hint then has to carry BOTH halves in full, since the
    // visible half is the one that got cut. (truncate is CSS-only, so the cell still holds the whole
    // string in the DOM — hence anchoring on the expression, which appears only in the popup.)
    expect(trigger.className).toContain('truncate');

    hover(trigger);

    const popup = (await screen.findByText('5 9-17 * * 1-5')).closest('[data-slot="tooltip-content"]');

    expect(popup).not.toBeNull();
    expect(popup!.textContent).toContain('At 5 minutes past the hour, between 09:00 AM and 05:59 PM, Monday through Friday');
  });

  it('reserves a fixed width for the schedule column in both modes', async () => {
    // jsdom has no layout engine, so the guard is the reserved-width class rather than a measured
    // pixel value. Without it the two halves size the column differently and flipping the switch
    // moves every other column with it (measured: Name 149→166px, Actions 278→310px).
    renderAt('/recurring');

    const scheduleHeader = (await screen.findByRole('button', { name: /Schedule/ })).closest('th')!;
    expect(scheduleHeader.className).toContain('w-72');

    fireEvent.click(screen.getByRole('button', { name: /Schedule/ }));

    expect(screen.getByRole('button', { name: /Cron/ }).closest('th')!.className).toContain('w-72');
    expect(cell(await rowFor('Inventory Sync'), 1).className).toContain('w-72');
  });

  it('remembers the choice across a remount', async () => {
    const first = renderAt('/recurring');
    fireEvent.click(await screen.findByRole('button', { name: /Schedule/ }));

    first.unmount();
    renderAt('/recurring');

    // A reading preference, not a per-visit one: someone who thinks in cron flips it once.
    expect(await screen.findByRole('button', { name: /Cron/ })).toBeTruthy();
    expect(within(await rowFor('Inventory Sync')).getByText('*/15 * * * *')).toBeTruthy();
  });

  it('a disabled definition shows no next execution but keeps its last one, linked', async () => {
    renderAt('/recurring');

    // 'Email Digest' is the disabled fixture, with a Failed last run whose job still exists.
    const row = await rowFor('Email Digest');

    expect(within(row).getByText('Disabled')).toBeTruthy();

    const dash = within(row).getByText('—');
    hover(dash);
    expect(await screen.findByText('Disabled — this recurring job will not execute')).toBeTruthy();

    const lastRunLinks = within(row)
      .getAllByRole('link')
      .filter((a) => a.getAttribute('href')?.startsWith('/detail/'));

    expect(lastRunLinks.length).toBe(2); // the relative timestamp and the Last Result badge

    // The linked cell reads relatively and reveals its exact instant on hover.
    expect(lastRunLinks[0].textContent).not.toMatch(minuteShape);
    hover(lastRunLinks[0]);
    expect(await screen.findByText(minuteShape)).toBeTruthy();
  });

  it('a cleaned-up run keeps its outcome and stops being a link', async () => {
    renderAt('/recurring');

    // 'Tax Calculation' is the monthly fixture: its job row was swept after JobExpirationTimeout,
    // but ExpirationCleanup stamped RecurringJobLog.FinalState first, so the result survives.
    const row = await rowFor('Tax Calculation');

    expect(within(row).getByText('Completed')).toBeTruthy();
    expect(within(row).getByText('(cleaned up)')).toBeTruthy();
    expect(
      within(row)
        .queryAllByRole('link')
        .filter((a) => a.getAttribute('href')?.startsWith('/detail/')).length,
    ).toBe(0);
  });

  it('a run swept before stamping existed still degrades to a bare Cleaned up', async () => {
    renderAt('/recurring');

    // 'Order Cleanup' has no FinalState — nothing can recover the outcome of a pre-upgrade sweep.
    const row = await rowFor('Order Cleanup');

    expect(within(row).getByText('Cleaned up')).toBeTruthy();
    expect(within(row).queryByText('(cleaned up)')).toBeNull();

    // The run still shows when it happened, and one combined hint carries both the exact instant
    // and why it is not a link — a single tooltip per element, never a hint inside a hint.
    hover(cell(row, CellIndex.lastExecution).querySelector('[data-slot="tooltip-trigger"]') as HTMLElement);
    expect(await screen.findByText(/the job for this run has been cleaned up/)).toBeTruthy();
    expect(
      within(row)
        .queryAllByRole('link')
        .filter((a) => a.getAttribute('href')?.startsWith('/detail/')).length,
    ).toBe(0);
  });

  it('a definition only ever triggered manually shows when it ran, linked', async () => {
    renderAt('/recurring');

    // 'Nightly Summary' is issue #472's case: the scheduler never fired it (lastExecution is null),
    // someone clicked Trigger, and the run completed. The cell used to read "Never" beside a result.
    const row = await rowFor('Nightly Summary');
    const last = cell(row, CellIndex.lastExecution);

    expect(within(last).queryByText('Never')).toBeNull();
    expect(within(row).getByText('Completed')).toBeTruthy();

    // The timestamp and the Last Result badge both open the manual run's job.
    const lastRunLinks = within(row)
      .getAllByRole('link')
      .filter((a) => a.getAttribute('href')?.startsWith('/detail/'));

    expect(lastRunLinks.length).toBe(2);
    expect(lastRunLinks[0].getAttribute('href')).toBe(lastRunLinks[1].getAttribute('href'));
    expect(last.contains(lastRunLinks[0])).toBe(true);
  });

  it('a manual trigger after a scheduled run moves the last execution to the manual run', async () => {
    renderAt('/recurring');

    // 'Business Hours Sync' fired on schedule and was then triggered by hand. The cell must show the
    // manual run's instant — the one its link and the Last Result badge belong to — not the
    // scheduler's own lastExecution.
    const fixture = recurringJobs.find((x) => x.name === 'Business Hours Sync')!;
    const row = await rowFor('Business Hours Sync');
    const last = cell(row, CellIndex.lastExecution);

    hover(within(last).getByRole('link'));

    expect(await screen.findByText(absoluteLabel(fixture.lastRunAt!, 'minute'))).toBeTruthy();
    expect(absoluteLabel(fixture.lastRunAt!, 'minute')).not.toBe(absoluteLabel(fixture.lastExecution!, 'minute'));
  });
});

describe('recurring detail', () => {
  // The Details card's "Last Execution:" line and the history table's body rows.
  const lastExecutionLine = async () =>
    (await screen.findByText(/^Last Execution:/)).parentElement as HTMLElement;

  const historyRows = async () => {
    const table = (await screen.findByText('Executed')).closest('table')!;

    return Array.from(table.querySelectorAll('tbody tr')) as HTMLElement[];
  };

  afterEach(() => {
    api.defaults.adapter = createDemoAdapter(false);
    vi.restoreAllMocks();
  });

  it('shows the server\'s reason when a trigger is refused while a run is in progress', async () => {
    const error = vi.spyOn(toast, 'error').mockImplementation(() => 0);
    api.defaults.adapter = refusingTriggers();
    renderAt(`/recurring/${encode('Morning Briefing')}`);

    fireEvent.click(await screen.findByRole('button', { name: 'Trigger' }));
    fireEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Trigger' }));

    await waitFor(() => expect(error).toHaveBeenCalledWith(inProgress));
    expect((screen.getByRole('button', { name: 'Trigger' }) as HTMLButtonElement).disabled).toBe(false);
  });

  // Enable, Disable and Delete used to discard their promise: a failed call showed nothing.
  it('shows an error when enabling fails, and stays disabled', async () => {
    const error = vi.spyOn(toast, 'error').mockImplementation(() => 0);
    api.defaults.adapter = failing('post', /\/enable$/);
    renderAt(`/recurring/${encode('Email Digest')}`);

    fireEvent.click(await screen.findByRole('button', { name: 'Enable' }));

    await waitFor(() => expect(error).toHaveBeenCalled());
    expect(screen.getByRole('button', { name: 'Enable' })).toBeTruthy();
  });

  it('shows an error when disabling fails, and stays enabled', async () => {
    const error = vi.spyOn(toast, 'error').mockImplementation(() => 0);
    api.defaults.adapter = failing('post', /\/disable$/);
    renderAt(`/recurring/${encode('Daily Report')}`);

    fireEvent.click(await screen.findByRole('button', { name: 'Disable' }));
    fireEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Disable' }));

    await waitFor(() => expect(error).toHaveBeenCalled());
    expect(screen.getByRole('button', { name: 'Disable' })).toBeTruthy();
  });

  it('shows an error when deleting fails, and stays on the page', async () => {
    const error = vi.spyOn(toast, 'error').mockImplementation(() => 0);
    api.defaults.adapter = failing('delete', /^\/recurring\/[^/]+$/);
    renderAt(`/recurring/${encode('Daily Report')}`);

    fireEvent.click(await screen.findByRole('button', { name: 'Delete' }));
    fireEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Remove' }));

    await waitFor(() => expect(error).toHaveBeenCalled());
    expect(screen.getByRole('heading', { name: 'Daily Report' })).toBeTruthy();
  });

  // Per-call mutation callbacks run only for the latest call: a second delete sent while the first was in flight
  // (refused 404 once the first had gone through) kept the page open on a deleted definition.
  it('sends nothing more while a delete is in flight, and leaves once it went through', async () => {
    const demo = createDemoAdapter(false);
    let deletes = 0;
    let release: (() => void) | null = null;
    api.defaults.adapter = (config: InternalAxiosRequestConfig) => {
      if (config.method === 'delete') {
        deletes++;
        if (deletes > 1) {
          const response = { status: 404, statusText: 'Not Found', headers: {}, config, data: {} } as AxiosResponse;

          return Promise.reject(new AxiosError('Request failed with status code 404', 'ERR_BAD_REQUEST', config, null, response));
        }

        return new Promise<AxiosResponse>((resolve) => {
          release = () => resolve({ status: 204, statusText: 'No Content', headers: {}, config, data: null } as AxiosResponse);
        });
      }

      return demo(config);
    };
    vi.spyOn(toast, 'error').mockImplementation(() => 0);
    renderAt(`/recurring/${encode('Daily Report')}`);

    fireEvent.click(await screen.findByRole('button', { name: 'Delete' }));
    fireEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Remove' }));
    await waitFor(() => expect(deletes).toBe(1));

    fireEvent.click(screen.getByRole('button', { name: 'Delete' }));
    const dialog = screen.queryByRole('alertdialog');
    if (dialog) {
      fireEvent.click(within(dialog).getByRole('button', { name: 'Remove' }));
    }

    await act(async () => release!());

    expect(deletes).toBe(1);
    expect(await screen.findByRole('columnheader', { name: /Next Execution/ })).toBeTruthy();
  });

  it('reports a definition only ever triggered manually the way the list does', async () => {
    renderAt(`/recurring/${encode('Nightly Summary')}`);

    // The scheduler never fired this one, so the line used to read "Never".
    const line = await lastExecutionLine();

    expect(line.textContent).not.toContain('Never');

    // Its history holds only its manual runs.
    expect((await historyRows()).length).toBe(2);
  });

  it('history shows a preserved outcome for a firing whose job row is gone', async () => {
    renderAt(`/recurring/${encode('Daily Report')}`);

    // The oldest fixture row has no job but a stamped Completed outcome: badge plus the note, and
    // its job id must not be a link. The two skipped rows above it stay Skipped.
    expect(await screen.findByText('Execution History')).toBeTruthy();

    const noteRow = screen.getByText('(cleaned up)').closest('tr')!;

    expect(within(noteRow).getByText('Completed')).toBeTruthy();
    expect(within(noteRow).queryAllByRole('link').length).toBe(0);

    hover(screen.getByText('(cleaned up)'));
    expect(await screen.findByText('The job for this run has been cleaned up')).toBeTruthy();
    expect(screen.getAllByText('Skipped').length).toBe(2);
  });

  it('shows the cron description outright, not just on hover', async () => {
    renderAt(`/recurring/${encode('Email Digest')}`);

    expect(await screen.findByText('At 06:00 PM, Monday through Friday')).toBeTruthy();
  });

  it('renders its instants to the minute and dashes the next execution while disabled', async () => {
    renderAt(`/recurring/${encode('Email Digest')}`);

    expect(await screen.findByText(/^Next Execution:/)).toBeTruthy();

    const dash = screen.getByText('—');
    hover(dash);
    expect(await screen.findByText('Disabled — this recurring job will not execute')).toBeTruthy();

    // Created / Updated / Last Execution / the Disabled badge — all to the minute, no seconds.
    expect(screen.getAllByText(minuteShape).length).toBeGreaterThanOrEqual(3);
  });

  it('shows the time zone and the end', async () => {
    renderAt(`/recurring/${encode('Morning Briefing')}`);

    expect(await screen.findByText('At 09:00 AM, Monday through Friday (Europe/Zagreb)')).toBeTruthy();
    expect(screen.getByText(/^Time zone:/).parentElement?.textContent).toBe('Time zone: Europe/Zagreb');
    expect(screen.getByText(/^Ends:/).parentElement?.textContent).toMatch(/^Ends: until \d{4}-\d{2}-\d{2} \d{2}:\d{2}$/);
    expect(screen.getByText(/^Scheduled runs:/).parentElement?.textContent).toBe('Scheduled runs: 14');
  });

  it('a definition registered without options reads UTC, with no end', async () => {
    renderAt(`/recurring/${encode('Email Digest')}`);

    expect(await screen.findByText('At 06:00 PM, Monday through Friday')).toBeTruthy();
    expect(screen.getByText(/^Time zone:/).parentElement?.textContent).toBe('Time zone: UTC');
    expect(screen.queryByText(/^Ends:/)).toBeNull();
  });

  it('an ended definition says why in place of its next execution', async () => {
    renderAt(`/recurring/${encode('Migration Backfill')}`);

    expect(await screen.findByText(/^Next Execution:/)).toBeTruthy();
    expect(screen.getByText(/^Next Execution:/).parentElement?.textContent).toBe('Next Execution: Ended after 3 of 3 runs');
    expect(screen.getByText('Ended')).toBeTruthy();
  });

  // A typed or mangled link: '.' is not URL-safe base64, so decoding the segment throws. The page must show its
  // not-found state, not let the throw reach the error boundary (which, without one here, fails the render).
  it('a segment that is not URL-safe base64 shows the not-found state', async () => {
    renderAt('/recurring/nightly.report');

    expect(await screen.findByText('Unable to load recurring job')).toBeTruthy();
  });

  // atob skips whitespace, so a whitespace-only segment decodes to an empty name: the page fetched nothing and
  // stayed on its loading state for good.
  it('a whitespace-only segment shows the not-found state', async () => {
    renderAt('/recurring/%20%20%20%20');

    expect(await screen.findByText('Unable to load recurring job')).toBeTruthy();
  });
});
