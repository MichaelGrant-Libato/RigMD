import { friendlyActionCategory, expandDiagnosticReadings, getReadingPresentation, readingEvidenceLabel, readingStatusLabel, type DiagnosticReading } from './diagnosticLanguage.ts';
import { getCheckOverview, getCheckStatus, getCheckEvidenceLabel } from './checkPresentation.ts';
import { getSessionCheckLabel } from './pastChecksFormatting.ts';
import { readingTone } from './diagnosticReadingVisuals.ts';
import { validReading } from './storageTelemetry.ts';
import { getFollowUpReadings } from './followUpReadings.ts';
import { friendlyToolName, friendlyVerification, getDiagnosticOverview, plainDiagnosticText } from './diagnosticLanguage.ts';
import type { ReportActionHistory } from './reportActionHistory.ts';
import type { DashboardSummary, HardwareStats, SessionSummary } from '../types/rigmd.ts';

export function formatDate(value: string | Date | null | undefined) {
  if (!value || (typeof value !== 'string' && !(value instanceof Date))) return 'Not available';
  const date = value instanceof Date ? value : new Date(value);
  if (!Number.isFinite(date.getTime())) return 'Not available';
  return date.toLocaleString(undefined, { month: 'short', day: 'numeric', year: 'numeric', hour: 'numeric', minute: '2-digit', second: '2-digit' });
}

export function buildReportFileName(sessionCode: string | null | undefined, generatedAt: Date) {
  const code = sessionCode?.replace(/[^a-zA-Z0-9_-]/g, '') || 'device';
  // Match the local calendar date shown by formatDate for this frozen report.
  const date = [generatedAt.getFullYear(), String(generatedAt.getMonth() + 1).padStart(2, '0'),
    String(generatedAt.getDate()).padStart(2, '0')].join('-');
  return `RigMD-Device-Report-${code}-${date}`;
}

type FieldValue = string | number | null | undefined;

function recordedValue(value: FieldValue): string | undefined {
  if (typeof value === 'number') return Number.isFinite(value) ? String(value) : undefined;
  if (typeof value !== 'string') return undefined;
  const text = value.trim();
  if (!text || /^(?:[-—]|n\/?a|unknown|unavailable|not available)(?:\s*\([^)]*\))?$/i.test(text)) return undefined;
  if (/^(?:(?:status |evidence |result )(?:not available|unavailable)|(?:status |source )?not recorded(?: in follow-up)?|not (?:verified|checked yet|applicable)|could not verify|evidence availability not recorded|unvalidated rating)[.!]?$/i.test(text)) return undefined;
  return text;
}

function inventoryValue(value?: string | null) {
  const name = recordedValue(value);
  return name && !/^unknown (?:cpu|processor|gpu|graphics|device|system|os|drive|disk|model)$/i.test(name) ? name : undefined;
}

function friendlyAction(action: string | null | undefined) {
  const value = recordedValue(action);
  return value && friendlyActionCategory(value);
}

export function getSessionDate(session: SessionSummary) {
  return [session.created_at, session.display_date].find(date => typeof date === 'string' && Number.isFinite(Date.parse(date))) ?? null;
}

export function sortSessionsNewestFirst(sessions: SessionSummary[]) {
  const timestamp = (session: SessionSummary) => Date.parse(getSessionDate(session) ?? '') || 0;
  return [...sessions].sort((a, b) => timestamp(b) - timestamp(a));
}

const kv = (label: string, value: string) => `${label} : ${value}`;
const size = (value: number) => `${value.toFixed(1)} GB`;
type Volume = NonNullable<HardwareStats['all_disks']>[number];
type Drive = NonNullable<HardwareStats['storage_drives']>[number];

function volumeUsage(total: unknown, used: unknown) {
  const capacity = validReading(total);
  const occupied = validReading(used);
  if (capacity === null || capacity === 0 || occupied === null || occupied > capacity) return undefined;
  return `${size(occupied)} used / ${size(capacity - occupied)} free (${size(capacity)} mounted capacity; ${(occupied / capacity * 100).toFixed(1)}% in use)`;
}

function storageSection(stats: HardwareStats): ReportSection | undefined {
  const drives = stats.storage_drives ?? [];
  const volumes = new Map<string, { volume: Volume; label: string; owner?: Drive }>();
  let unidentifiedVolume = false;
  function addVolume(volume: Volume, drive?: Drive) {
    const label = recordedValue(volume.mountpoint) ?? recordedValue(volume.drive);
    if (!label) { unidentifiedVolume = true; return; }
    const key = label.replace(/\//g, '\\').replace(/\\+$/, '').toUpperCase();
    const existing = volumes.get(key);
    const index = existing?.volume.disk_index ?? volume.disk_index;
    const owner = index == null ? drive : drives.find(candidate => candidate.disk_index === index);
    if (existing) {
      existing.owner ??= owner;
      return;
    }
    volumes.set(key, { volume, label, owner });
  }
  stats.all_disks?.forEach(volume => addVolume(volume));
  drives.forEach(drive => drive.volumes?.forEach(volume => addVolume(volume, drive)));

  const mounted = [...volumes.values()].map(({ volume, label, owner }) => {
    const fs = recordedValue(volume.fstype);
    return { volume, owner, row: fields([[fs ? `${label} (${fs})` : label, volumeUsage(volume.total_gb, volume.used_gb)]])[0] };
  });
  const entries = drives.flatMap<ReportEntry>(drive => {
    const model = inventoryValue(drive.model);
    const capacity = validReading(drive.size_gb);
    const details = fields([
      ['Drive type', inventoryValue(drive.type) ?? inventoryValue(drive.media_type)],
      ['Physical capacity', capacity ? size(capacity) : undefined],
      ['Reported drive status', drive.is_failing_smart === true ? 'Drive-health warning reported' : undefined],
    ]);
    const mountedHere = mounted.flatMap(({ owner, row }) => owner === drive && row ? [row] : []);
    if (!model && !details.length && !mountedHere.length) return [];
    const name = drive.disk_index == null ? 'Drive' : `Disk ${drive.disk_index}`;
    return [{ title: model ? `${name}: ${model}` : name, fields: [...details, ...mountedHere] }];
  });
  const otherVolumes = mounted.flatMap(({ owner, row }) => !owner && row ? [row] : []);
  if (!mounted.length && !unidentifiedVolume && !drives.length && stats.disk) {
    otherVolumes.push(...fields([['Primary volume', volumeUsage(stats.disk.total_gb, stats.disk.used_gb)]]));
  }
  if (otherVolumes.length) entries.push({ title: 'Mounted volumes', fields: otherVolumes });
  const complete = mounted.length > 1 && !unidentifiedVolume && mounted.every(({ row }) => row);
  const totalUsage = complete ? volumeUsage(
    mounted.reduce((sum, { volume }) => sum + volume.total_gb, 0),
    mounted.reduce((sum, { volume }) => sum + volume.used_gb, 0),
  ) : undefined;
  return entries.length ? { title: 'Storage details', fields: fields([['Total mounted-volume usage', totalUsage]]), entries } : undefined;
}

export type ReportField = { label: string; value: string };
export type ReportEntry = { title: string; fields: ReportField[]; notes?: string[]; status?: string };
export type ReportSection = { title: string; description?: string; fields?: ReportField[]; notes?: string[]; entries?: ReportEntry[] };
export type ReportDocument = { title: string; subtitle: string; sections: ReportSection[]; footer: string };
export type ReportInput = {
  stats: HardwareStats | null;
  dashboard?: DashboardSummary | null;
  hardwareUpdatedAt: Date | null;
  sessions: SessionSummary[];
  selectedSession?: SessionSummary | null;
  generatedAt?: Date;
  includeHistory?: boolean;
  actionHistory?: ReportActionHistory;
};
function fields(rows: readonly [string, FieldValue][]): ReportField[] {
  return rows.flatMap(([label, candidate]) => {
    const value = recordedValue(candidate);
    return value === undefined ? [] : [{ label, value }];
  });
}

const driveHealth = (reading: DiagnosticReading) => reading.metric_id === 'storage_health' ||
  /(?:disk|drive|storage)[\s-]+health|\bs\.?m\.?a\.?r\.?t\b/i.test(reading.label ?? '');

function hasSavedValue(reading: DiagnosticReading) {
  const value = recordedValue(reading.value);
  return Boolean(value && reading.evidence_kind !== 'unavailable' && readingTone(getReadingPresentation(reading).status) !== 'unknown' &&
    !/unverified|not verified/i.test(reading.status ?? '') &&
    !/^(?:could not (?:verify|measure|be checked)|not measured|no (?:data|reading)(?: available)?)[.!]?$/i.test(value));
}

function reportedDriveWarning(reading: DiagnosticReading) {
  return hasSavedValue(reading) && /^(?:high|elevated|warning|critical|still needs attention)$/i.test(reading.status ?? '') &&
    !/^(?:no\b|ok$|healthy\b|normal\b)/i.test(reading.value?.trim() ?? '');
}

function isReportReading(reading: DiagnosticReading) {
  return driveHealth(reading) ? reportedDriveWarning(reading) : hasSavedValue(reading);
}

function savedReadings(title: string, readings?: DiagnosticReading[]): ReportSection | undefined {
  const shownExplanations = new Set<string>();
  const entries = expandDiagnosticReadings(readings ?? []).filter(isReportReading).map<ReportEntry>(reading => {
    const isDriveHealth = driveHealth(reading);
    const view = getReadingPresentation(reading);
    const status = isDriveHealth ? 'attention' : readingTone(view.status);
    const evidence = readingEvidenceLabel(reading);
    const explanation = isDriveHealth ? '' : plainDiagnosticText(reading.meaning);
    const showExplanation = explanation && !shownExplanations.has(explanation);
    if (showExplanation) shownExplanations.add(explanation);
    return {
      title: view.label,
      status,
      fields: fields([
        ['Reading', view.value], ['Status', readingStatusLabel(reading)],
        ['Evidence', evidence === 'Saved reading; evidence type not recorded' ? undefined : evidence],
        ['Recorded', formatDate(reading.captured_at)],
        ['Explanation', showExplanation ? explanation : undefined],
        ['Query window', reading.window_kind], ['Window start', formatDate(reading.window_start)], ['Window end', formatDate(reading.window_end)],
      ]),
    };
  });
  if (!entries.length) return undefined;
  const warnings = entries.filter(row => row.status === 'attention').length;
  return { title, fields: fields([['Readings needing review', warnings || undefined]]), entries };
}

function originalFinding(check: SessionSummary) {
  const evidence = getCheckEvidenceLabel(check);
  if (evidence === 'Crash records checked') return getCheckOverview(check).summary;
  const category = recordedValue(check.diagnosed_category);
  if (!category || /unavailable|could not verify/i.test(category) || evidence === 'Crash records not verified') return undefined;
  if (/no active issue|no issue detected/i.test(category) && !expandDiagnosticReadings(check.proof ?? []).some(isReportReading)) return undefined;
  if (/storage health|smart/i.test(category) && !check.proof?.some(row => driveHealth(row) && reportedDriveWarning(row))) return undefined;
  // Some legacy narrative summaries used default numeric values. Measurements come from saved evidence rows.
  return getDiagnosticOverview(category, check.proof).title;
}

function followUpStatus(check: SessionSummary, latest: DiagnosticReading[]) {
  const warnedAboutDrive = check.proof?.some(row => driveHealth(row) && reportedDriveWarning(row));
  // Keep missing evidence in the comparison so an omitted reading cannot clear a warning.
  const proof = latest.map(row => !hasSavedValue(row) || (warnedAboutDrive && driveHealth(row) && !reportedDriveWarning(row))
    ? { ...row, status: 'unknown', value: 'Unavailable' } : row);
  const status = getCheckStatus({ ...check, resolution_proof: proof }).label;
  return status === 'Awaiting follow-up' ? undefined : status;
}

function followUpReadings(check: SessionSummary) {
  return check.resolution_proof?.length ? getFollowUpReadings(check.proof, check.resolution_proof) : [];
}

function explanationSource(check: SessionSummary) {
  if (check.explanation_source === 'local') return 'Built-in guidance';
  if (check.explanation_source !== 'gemini') return undefined;
  const model = recordedValue(check.explanation_model);
  return model ? `Gemini (${model})` : 'Gemini';
}

export function buildReportDocument({
  stats, dashboard, hardwareUpdatedAt, sessions, selectedSession,
  generatedAt = new Date(), includeHistory = true, actionHistory,
}: ReportInput): ReportDocument {
  const sorted = sortSessionsNewestFirst(sessions);
  const selected = selectedSession === undefined
    ? sorted[0] ?? dashboard?.last_saved_session ?? dashboard?.last_diagnosis : selectedSession;
  const deviceName = inventoryValue(stats?.device_name);
  const os = inventoryValue(stats?.os_version);
  const sections: ReportSection[] = [{
    title: 'Report details',
    fields: fields([['Generated', formatDate(generatedAt)], ['System name', deviceName], ['Operating system', os]]),
  }];
  if (selected) {
    const original = savedReadings('Original saved readings', selected.proof);
    const followUp = followUpReadings(selected);
    const latest = savedReadings('Latest saved follow-up readings', followUp);
    const coverage = getCheckEvidenceLabel(selected);
    sections.push({
      title: 'Selected saved check',
      fields: fields([
        ['Saved check ID', recordedValue(selected.session_code) ?? selected.session_id],
        ['Check date', formatDate(getSessionDate(selected))],
        ['Selected check', getSessionCheckLabel(selected)],
        ['Trigger / symptom', selected.symptom_type],
        ['Original finding', originalFinding(selected)],
        ['Original next step', recordedValue(plainDiagnosticText(selected.recommended_next_step)) ?? friendlyAction(selected.action_category)],
        ['Explanation source', explanationSource(selected)],
        ['Evidence coverage', original ? coverage : undefined],
        ['Latest follow-up', followUpStatus(selected, followUp)],
        ['Follow-up time', formatDate(selected.resolution_checked_at)],
      ]),
    });
    if (original) sections.push(original);
    if (latest) sections.push(latest);
    if (actionHistory?.runs.length) sections.push({
      title: 'Recorded actions',
      entries: [...actionHistory.runs].sort((a, b) => (Date.parse(b.created_at) || 0) - (Date.parse(a.created_at) || 0))
        .flatMap<ReportEntry>(run => run.attempts.length ? run.attempts.map(attempt => ({
          title: friendlyToolName(attempt.action_code),
          status: 'action',
          fields: [
            ...fields([
              ['Action recorded', formatDate(attempt.created_at)], ['Run status (saved)', run.status],
              ['Run finished', formatDate(run.completed_at)], ['Action verification (saved)', friendlyVerification(attempt.verification_status)],
              ['Execution summary', attempt.execution_summary],
            ]),
            ...(attempt.proof ?? []).flatMap(proof => {
              const label = recordedValue(proof.label) ?? 'Action evidence';
              return fields([[`${label} - before`, proof.before], [`${label} - after`, proof.after],
                [`${label} - saved status`, proof.status], [`${label} - explanation`, proof.meaning]]);
            }),
          ],
        })) : [{ title: 'Recorded action run', fields: fields([['Run recorded', formatDate(run.created_at)],
          ['Run status (saved)', run.status], ['Run finished', formatDate(run.completed_at)]]) }]),
    });
    else if (recordedValue(selected.last_action_summary)) sections.push({
      title: 'Recorded action', fields: fields([['Last recorded action summary', selected.last_action_summary]]),
    });
  }

  if (stats) {
    const ramTotal = validReading(stats.ram?.total_gb);
    const ramPercent = validReading(stats.ram?.usage_percent);
    const ram = ramTotal ? `${size(ramTotal)} total${ramPercent !== null && ramPercent <= 100 ? ` (${ramPercent.toFixed(1)}% in use)` : ''}` : undefined;
    const hardware = fields([['Processor (CPU)', inventoryValue(stats.cpu?.name)], ['Memory (RAM)', ram], ['Graphics (GPU)', inventoryValue(stats.gpu?.name)]]);
    const storage = storageSection(stats);
    const deviceInfo = hardware.length || storage || deviceName || os;
    if (deviceInfo) hardware.unshift(...fields([['Hardware snapshot time', formatDate(hardwareUpdatedAt)]]));
    if (hardware.length) sections.push({ title: 'Hardware snapshot', fields: hardware });
    if (storage) sections.push(storage);
  }

  if (includeHistory && dashboard) sections.push({
    title: 'Saved history summary',
    fields: fields([
      ['Summary recorded', formatDate(dashboard.server_time)], ['Total saved checks', dashboard.totals.total_sessions],
      ['Checks this month', dashboard.totals.this_month_count], ['Recurring patterns', dashboard.recurring_issues_count],
      ['Saved warning occurrences', dashboard.warning_signs_active_count], ['Checks marked escalate', dashboard.totals.escalated_count],
    ]),
  });
  if (includeHistory && sorted.length) sections.push({
    title: 'Recent saved checks',
    entries: sorted.slice(0, 8).map(session => ({
      title: `${session.session_code || session.session_id} - ${getSessionCheckLabel(session)}`,
      fields: fields([
        ['Check date', formatDate(getSessionDate(session))], ['Trigger / symptom', session.symptom_type],
        ['Original finding', originalFinding(session)],
        ['Original next step', recordedValue(plainDiagnosticText(session.recommended_next_step)) ?? friendlyAction(session.action_category)],
        ['Follow-up', followUpStatus(session, followUpReadings(session))],
      ]),
    })),
  });
  return {
    title: 'RigMD Device Check Report',
    subtitle: selected ? getSessionCheckLabel(selected) : 'Device information',
    sections,
    footer: 'RigMD provides device checkup guidance and device-reading-based triage. It does not replace in-person professional hardware diagnosis or repair.',
  };
}

export function reportDocumentText(report: ReportDocument) {
  const fields = (rows: ReportField[] = []) => rows.map(row => kv(row.label, row.value));
  return [report.title, report.subtitle,
    ...report.sections.flatMap(section => [
      '', section.title.toUpperCase(),
      ...(section.description ? [section.description] : []),
      ...fields(section.fields),
      ...(section.notes ?? []),
      ...(section.entries ?? []).flatMap((entry, index) => [
        '', `${index + 1}. ${entry.title}`, ...fields(entry.fields), ...(entry.notes ?? []),
      ]),
    ]),
    '', 'ABOUT THIS REPORT', report.footer,
  ].join('\n');
}

export function buildReportText(input: ReportInput) {
  return reportDocumentText(buildReportDocument(input));
}
