import { REVIEW_THRESHOLDS, percentReviewStatus } from './reviewThresholds.ts';

interface VolumeStatusRow {
  drive?: string;
  mountpoint?: string;
  total_gb?: number | null;
  used_gb?: number | null;
  free_gb?: number | null;
  usage_percent?: number | null;
}

const volumeLetter = (value?: string | null) => value?.trim().replace(/\\+$/, '').toUpperCase();

export function selectedDriveLabel(drive: { media_type?: string | null; bus_type?: string | null; type?: string | null; volumes?: VolumeStatusRow[] }) {
  const media = drive.media_type?.trim().toUpperCase();
  const bus = drive.bus_type?.trim();
  const type = media === 'SSD' || media === 'HDD' || media === 'SCM' ? [bus, media].filter(Boolean).join(' ') : drive.type?.trim();
  const letters = (drive.volumes ?? []).map(volume => volumeLetter(volume.drive)).filter(Boolean).join(', ');
  return [type && !/^(unknown|not available)$/i.test(type) ? type : '', letters].filter(Boolean).join(' · ');
}

function volumeFreeGb(row: VolumeStatusRow): number | null {
  if (typeof row.free_gb === 'number' && Number.isFinite(row.free_gb) && row.free_gb >= 0) return row.free_gb;
  if (typeof row.total_gb === 'number' && Number.isFinite(row.total_gb) && row.total_gb > 0 &&
      typeof row.used_gb === 'number' && Number.isFinite(row.used_gb) && row.used_gb >= 0 && row.used_gb <= row.total_gb) {
    return row.total_gb - row.used_gb;
  }
  return null;
}

export function storageReviewStatus(stats?: {
  windows_volume?: string | null;
  all_disks?: VolumeStatusRow[];
  storage_drives?: Array<{ usage_percent?: number | null; size_gb?: number | null; used_gb?: number | null }>;
  disk?: { total_gb?: number; usage_percent?: number | null };
} | null): 'unknown' | 'high' | 'normal' {
  if (stats?.all_disks?.length) {
    const rows = stats.all_disks;
    const systemDrive = volumeLetter(stats.windows_volume) ?? 'C:';
    const isSystemVolume = (row: VolumeStatusRow) => volumeLetter(row.drive ?? row.mountpoint) === systemDrive;
    const hasSystemVolume = rows.some(isSystemVolume);
    const statuses = rows.map((row) => {
      const base = percentReviewStatus(row.usage_percent, REVIEW_THRESHOLDS.storage);
      if (base !== 'high' || !hasSystemVolume || isSystemVolume(row)) return base;
      const usage = row.usage_percent ?? 0;
      const freeGb = volumeFreeGb(row);
      return usage >= 90 && (freeGb === null || freeGb < 25) ? 'high' : 'normal';
    });
    return statuses.includes('high') ? 'high' : statuses.includes('unknown') ? 'unknown' : 'normal';
  }
  const rows = stats?.storage_drives?.length ? stats.storage_drives
    : stats?.disk?.total_gb && stats.disk.total_gb > 0 ? [stats.disk] : [];
  const statuses = rows.map(row => percentReviewStatus(row.usage_percent, REVIEW_THRESHOLDS.storage));
  return statuses.includes('high') ? 'high' : !statuses.length || statuses.includes('unknown') ? 'unknown' : 'normal';
}

/** Match physical disk numbers exactly; disk 1 must never match disk 10. */
export function findDiskReading<T extends { DeviceId: string }>(readings: T[], diskIndex: number | null | undefined): T | undefined {
  if (diskIndex == null || !Number.isInteger(diskIndex)) return undefined;
  return readings.find((reading) => {
    const match = /^(\d+)(?:\s|$)/.exec(String(reading.DeviceId).trim());
    return match !== null && Number(match[1]) === diskIndex;
  });
}

export function validReading(value: unknown): number | null {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : null;
}

export function formatDiskRate(value: number | null): string {
  if (value === null) return 'Not available';
  return value >= 1024 ? `${(value / 1024).toFixed(1)} MB/s` : `${value.toFixed(1)} KB/s`;
}

interface StorageCapacity {
  used_gb?: number | null;
  size_gb?: number | null;
  usage_percent?: number | null;
}

export function storageUsagePercent(drive: StorageCapacity): number | null {
  const supplied = validReading(drive.usage_percent);
  if (supplied !== null && supplied <= 100) return supplied;
  const total = validReading(drive.size_gb);
  const used = validReading(drive.used_gb);
  return total !== null && total > 0 && used !== null && used <= total
    ? used / total * 100 : null;
}

export function formatStorageCapacity(usedValue: unknown, totalValue: unknown): string {
  const total = validReading(totalValue);
  const used = validReading(usedValue);
  if (total === null || total === 0) return 'Not available';
  return used !== null && used <= total
    ? `${used.toFixed(1)} / ${total.toFixed(1)} GB used`
    : `${total.toFixed(1)} GB total`;
}

export function storageCapacitySummary(
  drives: StorageCapacity[],
  fallback?: { used_gb?: number; total_gb?: number } | null,
): string {
  if (drives.length === 0) return formatStorageCapacity(fallback?.used_gb, fallback?.total_gb);
  const totals = drives.map(drive => validReading(drive.size_gb));
  if (totals.some(total => total === null || total === 0)) return 'Not available';
  const total = totals.reduce<number>((sum, value) => sum + (value ?? 0), 0);
  const usedValues = drives.map(drive => validReading(drive.used_gb));
  const hasCompleteUsage = usedValues.every((used, index) => used !== null && used <= totals[index]!);
  const used = hasCompleteUsage ? usedValues.reduce<number>((sum, value) => sum + (value ?? 0), 0) : null;
  return formatStorageCapacity(used, total);
}
