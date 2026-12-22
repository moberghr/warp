import { describe, it, expect } from 'vitest';
import { encodeUrlSafeId, tryDecodeUrlSafeId } from './urlSafeId';

describe('tryDecodeUrlSafeId', () => {
  it('round-trips a name with a slash and spaces', () => {
    expect(tryDecodeUrlSafeId(encodeUrlSafeId('reports/daily run'))).toBe('reports/daily run');
  });

  it('is null for a missing segment, one that is not URL-safe base64, and one that decodes to nothing', () => {
    expect(tryDecodeUrlSafeId(undefined)).toBeNull();
    expect(tryDecodeUrlSafeId('nightly.report')).toBeNull();
    // atob skips whitespace, so this decodes to "": no recurring job or metric has an empty name.
    expect(tryDecodeUrlSafeId('    ')).toBeNull();
  });
});
