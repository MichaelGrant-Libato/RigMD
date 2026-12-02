export interface DriveHealthTarget {
  number: number;
  model: string;
  size_gb?: number;
  volumes?: string[];
  type?: string;
}

export interface BuiltInToolTargetInput {
  diagnosis_mode?: string;
  component_ids?: string | string[];
  scenario_id?: string;
  component_status?: string;
  session_id?: string;
  proof?: Array<{ metric_id?: string; label?: string; status?: string }>;
  drive_health_targets?: DriveHealthTarget[];
}

export interface SelectedBuiltInTools {
  appActivityMetric: 'cpu' | 'memory' | null;
  showConnectionTest: boolean;
  showBootHistory: boolean;
  showBatteryHealth: boolean;
  showCrashRecords: boolean;
  driveTargets: DriveHealthTarget[];
}

export function scopeDriveHealthTargets(drives: DriveHealthTarget[], warningIds: Iterable<string>): DriveHealthTarget[] {
  const ids = [...warningIds];
  const volumes = ids.flatMap(id => /^storage_usage_([a-z]:)\\?$/i.exec(id)?.[1]?.toUpperCase() ?? []);
  if (!volumes.length || ids.includes('storage_health')) return drives;
  return drives.filter(drive => drive.volumes?.some(volume => volumes.includes(volume.replace(/\\+$/, '').toUpperCase())));
}

function normalizeComponents(input?: string | string[]): Set<string> {
  if (!input) return new Set();
  if (Array.isArray(input)) {
    return new Set(input.map(item => String(item).trim().toLowerCase()).filter(Boolean));
  }
  try {
    const parsed = JSON.parse(input);
    if (Array.isArray(parsed)) {
      return new Set(parsed.map(item => String(item).trim().toLowerCase()).filter(Boolean));
    }
  } catch {
    // Handle comma-delimited strings if not valid JSON.
  }
  return new Set(input.split(',').map(item => item.trim().toLowerCase()).filter(Boolean));
}

export function selectBuiltInToolsForCheck(report: BuiltInToolTargetInput | null | undefined): SelectedBuiltInTools {
  if (!report || report.component_status === 'NotPresent') {
    return {
      appActivityMetric: null,
      showConnectionTest: false,
      showBootHistory: false,
      showBatteryHealth: false,
      showCrashRecords: false,
      driveTargets: [],
    };
  }

  const mode = (report.diagnosis_mode ?? '').trim().toLowerCase();
  const scenario = (report.scenario_id ?? '').trim().toLowerCase();
  const components = normalizeComponents(report.component_ids);
  const metricIds = new Set(
    (report.proof ?? []).map(p => (p.metric_id ?? '').trim().toLowerCase()).filter(Boolean),
  );
  const attentionIds = new Set(
    (report.proof ?? [])
      .filter(p => /high|elevated|attention/i.test(p.status ?? ''))
      .map(p => (p.metric_id ?? '').trim().toLowerCase()),
  );

  const hasMetricPrefix = (prefix: string) =>
    Array.from(metricIds).some(id => id.startsWith(prefix));
  const hasAttentionPrefix = (prefix: string) =>
    Array.from(attentionIds).some(id => id.startsWith(prefix));

  const memoryAttention =
    hasAttentionPrefix('memory_') ||
    (mode === 'component' && components.has('memory')) ||
    metricIds.has('memory_commit');
  const cpuAttention =
    hasAttentionPrefix('cpu_') ||
    scenario === 'slow-system' ||
    scenario === 'stuttering-freezing' ||
    scenario === 'overheating-loud-fan' ||
    components.has('cpu');
  const appActivityMetric: 'cpu' | 'memory' | null = memoryAttention
    ? 'memory'
    : cpuAttention || metricIds.has('cpu_usage') || metricIds.has('memory_usage')
      ? 'cpu'
      : null;

  const showConnectionTest =
    hasMetricPrefix('network_') ||
    components.has('network') ||
    scenario === 'network-problem' ||
    scenario === 'network-issue';

  const showBootHistory =
    metricIds.has('startup_impact') ||
    metricIds.has('os_pending_reboot') ||
    components.has('startup') ||
    scenario === 'slow-boot' ||
    scenario === 'slow-system';

  const showBatteryHealth =
    hasMetricPrefix('battery_') ||
    components.has('battery') ||
    scenario === 'rapid-battery-drain';

  const showCrashRecords =
    Boolean(report.session_id) &&
    (metricIds.has('application_crash_history') || metricIds.has('system_crash_history'));

  const storageInScope =
    hasMetricPrefix('storage_') ||
    metricIds.has('disk_io_activity') ||
    components.has('storage') ||
    scenario === 'storage-problem' ||
    scenario === 'disk-full' ||
    scenario === 'slow-system' ||
    scenario === 'stuttering-freezing' ||
    mode === 'full';

  const driveTargets = storageInScope ? scopeDriveHealthTargets(report.drive_health_targets ?? [], attentionIds) : [];

  return {
    appActivityMetric,
    showConnectionTest,
    showBootHistory,
    showBatteryHealth,
    showCrashRecords,
    driveTargets,
  };
}
