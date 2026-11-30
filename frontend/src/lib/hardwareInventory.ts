function positiveCount(value: unknown): number | null {
  return typeof value === 'number' && Number.isSafeInteger(value) && value > 0 ? value : null;
}

export function memorySlotSummary(used?: number | null, total?: number | null): string {
  const installed = positiveCount(used);
  const availablePositions = positiveCount(total);
  if (installed !== null && availablePositions !== null)
    return installed <= availablePositions ? `${installed} of ${availablePositions} reported` : 'Unavailable';
  if (installed !== null) return `${installed} reported; total unavailable`;
  if (availablePositions !== null) return `${availablePositions} total; used count unavailable`;
  return 'Unavailable';
}

export function desktopDisplayCount(count?: number | null): string {
  const reported = positiveCount(count);
  return reported === null ? 'Unavailable' : String(reported);
}

const HARDWARE_PLACEHOLDERS = new Set([
  'default string',
  'to be filled by o.e.m',
  'system product name',
  'system manufacturer',
  'system version',
  'base board',
  'not specified',
  'not applicable',
  'none',
  'n/a',
  'unknown',
  'unavailable',
  'standard/auto-managed',
]);

export function cleanHardwareIdentity(value?: string | null): string {
  if (!value) return 'Not available';
  const normalized = value.trim().replace(/\s*\(Auto-Managed\)$/i, '').trim();
  const key = normalized.replace(/\.+$/, '').toLowerCase();
  if (!normalized || HARDWARE_PLACEHOLDERS.has(key)) return 'Not available';
  return normalized;
}
