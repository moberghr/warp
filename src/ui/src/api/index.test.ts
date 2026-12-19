import { beforeEach, describe, expect, it, vi } from 'vitest';

const { get, post } = vi.hoisted(() => ({
  get: vi.fn(() => Promise.resolve({ data: {} })),
  post: vi.fn(() => Promise.resolve({ data: {} })),
}));

vi.mock('./client', () => ({ default: { get, post, delete: vi.fn() } }));

import { getDetail, pauseServer, requeueJob } from './index';

describe('api paths', () => {
  beforeEach(() => {
    get.mockClear();
    post.mockClear();
  });

  // An id from the address bar is one path segment, whatever characters it holds.
  it('encodes an id placed in a path', async () => {
    await requeueJob('a/../b');
    await pauseServer('x?y#z');
    await getDetail('c/d');

    expect(post).toHaveBeenCalledWith('/jobs/a%2F..%2Fb/requeue');
    expect(post).toHaveBeenCalledWith('/servers/x%3Fy%23z/pause');
    expect(get).toHaveBeenCalledWith('/detail/c%2Fd');
  });
});
