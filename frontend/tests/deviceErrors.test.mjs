import test from 'node:test';
import assert from 'node:assert/strict';
import { classifyDeviceErrors, inferHardwareHint } from '../src/lib/deviceErrors.ts';

test('inferHardwareHint extracts vendor and hardware prefix without instance serials', () => {
  const hint = inferHardwareHint('PCI\\VEN_8086&DEV_A840&SUBSYS_231417AA&REV_10\\3&11583659&0&A0');
  assert.equal(hint, 'Intel PCI hardware (PCI\\VEN_8086&DEV_A840)');
  assert.equal(inferHardwareHint('ROOT\\COMPOSITEBUS\\0000'), '');
});

test('classifyDeviceErrors separates missing drivers (Code 28) from faults and filters disabled/disconnected devices', () => {
  const result = classifyDeviceErrors([
    {
      name: 'PCI Device',
      device_id: 'PCI\\VEN_8086&DEV_A840&SUBSYS_231417AA\\3&11583659&0&A0',
      error_code: 28,
      description: 'Windows does not have a driver installed for this device (Code 28).',
    },
    {
      name: 'NVIDIA GeForce RTX',
      device_id: 'PCI\\VEN_10DE&DEV_2484\\4&1234',
      error_code: 43,
      description: 'Device reported problems.',
    },
    {
      name: 'Integrated Camera',
      device_id: 'USB\\VID_04F2&PID_B711\\0001',
      error_code: 22,
      description: 'Disabled',
    },
    {
      name: 'External Dock Audio',
      device_id: 'USB\\VID_17AA&PID_1048\\0001',
      error_code: 45,
      description: 'Not connected',
    },
  ]);

  assert.equal(result.missingDrivers.length, 1);
  assert.equal(result.missingDrivers[0].name, 'PCI Device');
  assert.equal(result.missingDrivers[0].category, 'driver_missing');
  assert.equal(result.missingDrivers[0].hint, 'Intel PCI hardware (PCI\\VEN_8086&DEV_A840)');
  assert.match(result.missingDrivers[0].meaning, /driver installed/i);

  assert.equal(result.faults.length, 1);
  assert.equal(result.faults[0].name, 'NVIDIA GeForce RTX');
  assert.equal(result.faults[0].category, 'fault');

  assert.equal(result.ignoredCount, 2);
});
