import test from 'node:test';
import assert from 'node:assert/strict';
import { selectBuiltInToolsForCheck } from '../src/lib/builtInToolsSelection.ts';
import { cleanHardwareIdentity } from '../src/lib/hardwareInventory.ts';
import { getReadingBeginnerHelp } from '../src/lib/diagnosticLanguage.ts';

test('selectBuiltInToolsForCheck maps built-in panels across scenarios without leaving RigMD', () => {
  const driveTarget = { number: 0, model: 'NVMe SSD', size_gb: 512, volumes: ['C:\\'] };

  const slowSystem = selectBuiltInToolsForCheck({
    diagnosis_mode: 'scenario',
    scenario_id: 'slow-system',
    proof: [{ metric_id: 'cpu_usage', status: 'normal' }, { metric_id: 'disk_io_activity', status: 'high' }],
    drive_health_targets: [driveTarget],
  });
  assert.equal(slowSystem.appActivityMetric, 'cpu');
  assert.equal(slowSystem.showBootHistory, true);
  assert.deepEqual(slowSystem.driveTargets, [driveTarget]);

  const memoryFocus = selectBuiltInToolsForCheck({
    diagnosis_mode: 'component',
    component_ids: ['memory'],
    proof: [{ metric_id: 'memory_usage', status: 'high' }],
  });
  assert.equal(memoryFocus.appActivityMetric, 'memory');

  const networkFocus = selectBuiltInToolsForCheck({
    diagnosis_mode: 'scenario',
    scenario_id: 'network-problem',
    proof: [{ metric_id: 'network_loss', status: 'high' }],
  });
  assert.equal(networkFocus.showConnectionTest, true);

  const batteryMissing = selectBuiltInToolsForCheck({
    diagnosis_mode: 'component',
    component_ids: ['battery'],
    component_status: 'NotPresent',
  });
  assert.equal(batteryMissing.showBatteryHealth, false);
  assert.equal(batteryMissing.appActivityMetric, null);
});

test('cleanHardwareIdentity strips Auto-Managed and rejects OEM placeholders', () => {
  assert.equal(cleanHardwareIdentity('21NS0001US (Auto-Managed)'), '21NS0001US');
  assert.equal(cleanHardwareIdentity('Standard/Auto-Managed'), 'Not available');
  assert.equal(cleanHardwareIdentity('Default string'), 'Not available');
  assert.equal(cleanHardwareIdentity('To be filled by O.E.M.'), 'Not available');
  assert.equal(cleanHardwareIdentity('LENOVO ThinkPad X1 Carbon'), 'LENOVO ThinkPad X1 Carbon');
});

test('getReadingBeginnerHelp explains key metrics and technical acronyms in plain English', () => {
  for (const reading of [
    { metric_id: 'disk_io_activity', label: 'Disk I/O activity' },
    { metric_id: 'cpu_clock_throttle', label: 'Processor clock throttle' },
    { metric_id: 'memory_commit', label: 'Virtual memory commit' },
    { metric_id: 'os_pending_reboot', label: 'Pending Windows restart' },
    { metric_id: 'network_loss', label: 'Connection test data lost', meaning: 'ICMP ping failed while HTTPS succeeded.' },
    { metric_id: 'system_crash_history', label: 'System crash records', meaning: 'Display TDR Event 4101 reported.' },
  ]) {
    const help = getReadingBeginnerHelp(reading);
    assert.ok(help, `Expected beginner help for ${reading.metric_id}`);
    assert.ok(help.summary.length > 20);
    assert.ok(help.whyItMatters.length > 20);
  }
});
