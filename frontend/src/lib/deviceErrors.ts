export interface RawDeviceError {
  name: string;
  device_id: string;
  pnp_class?: string;
  error_code: number;
  error_category?: string;
  error_meaning?: string;
  hardware_hint?: string;
  description: string;
}

export interface ClassifiedDeviceError extends RawDeviceError {
  category: 'driver_missing' | 'fault' | 'disabled' | 'disconnected';
  meaning: string;
  hint: string;
}

const KNOWN_VENDORS: Record<string, string> = {
  '8086': 'Intel',
  '8087': 'Intel',
  '1022': 'AMD',
  '1002': 'AMD',
  '10DE': 'NVIDIA',
  '10EC': 'Realtek',
  '0BDA': 'Realtek',
  '17AA': 'Lenovo',
  '14C3': 'MediaTek',
  '168C': 'Qualcomm Atheros',
  '17CB': 'Qualcomm',
  '104C': 'Texas Instruments',
  '1B21': 'ASMedia',
  '1912': 'Renesas',
  '14E4': 'Broadcom',
  '1180': 'Ricoh',
};

const CODE_MEANINGS: Record<number, string> = {
  1: 'This device is not configured correctly in Windows (Code 1).',
  3: 'The driver for this device may be corrupted or Windows is low on resources (Code 3).',
  10: 'This device could not start (Code 10).',
  12: 'Not enough free system resources are available for this device (Code 12).',
  18: 'The drivers for this device need to be reinstalled (Code 18).',
  19: 'Windows could not start this device due to incomplete configuration data (Code 19).',
  21: 'Windows is currently removing this device (Code 21).',
  22: 'This device is disabled in Windows Device Manager (Code 22).',
  24: 'This device is not present, not working properly, or missing drivers (Code 24).',
  28: 'Windows does not have a driver installed for this device (Code 28).',
  29: 'This device is disabled because system firmware did not assign resources to it (Code 29).',
  31: 'Windows could not load the drivers required for this device (Code 31).',
  32: 'The startup driver service for this device has been disabled (Code 32).',
  37: 'Windows could not initialize the driver for this hardware (Code 37).',
  39: 'Windows could not load the device driver because it may be missing or corrupted (Code 39).',
  43: 'Windows stopped this device because it reported a problem (Code 43).',
  45: 'This hardware device is not currently connected to the computer (Code 45).',
  47: 'Windows cannot use this device until the computer is restarted (Code 47).',
  52: "Windows cannot verify the digital signature for this device's driver (Code 52).",
};

export function inferHardwareHint(deviceId: string | undefined): string {
  if (!deviceId) return '';
  const match = /^(PCI|USB|HDAUDIO|ACPI)\\(?:VEN|VID)_([0-9A-Fa-f]{4})(?:&(?:DEV|PID)_([0-9A-Fa-f]{4}))?/i.exec(
    deviceId.trim(),
  );
  if (!match) return '';
  const bus = match[1].toUpperCase();
  const vendor = match[2].toUpperCase();
  const product = match[3] ? match[3].toUpperCase() : '';
  const prefix =
    bus === 'USB'
      ? `USB\\VID_${vendor}${product ? `&PID_${product}` : ''}`
      : `${bus}\\VEN_${vendor}${product ? `&DEV_${product}` : ''}`;
  const vendorName = KNOWN_VENDORS[vendor];
  return vendorName ? `${vendorName} ${bus} hardware (${prefix})` : `${bus} hardware (${prefix})`;
}

export function resolveDeviceErrorCategory(
  error: Pick<RawDeviceError, 'error_code' | 'error_category'>,
): ClassifiedDeviceError['category'] {
  if (
    error.error_category === 'disabled' ||
    error.error_category === 'disconnected' ||
    error.error_category === 'driver_missing' ||
    error.error_category === 'fault'
  ) {
    return error.error_category;
  }
  if (error.error_code === 22) return 'disabled';
  if (error.error_code === 45) return 'disconnected';
  if (error.error_code === 28) return 'driver_missing';
  return 'fault';
}

export function classifyDeviceErrors(errors: RawDeviceError[] | null | undefined): {
  faults: ClassifiedDeviceError[];
  missingDrivers: ClassifiedDeviceError[];
  ignoredCount: number;
} {
  const faults: ClassifiedDeviceError[] = [];
  const missingDrivers: ClassifiedDeviceError[] = [];
  let ignoredCount = 0;

  for (const raw of errors ?? []) {
    if (!raw || !raw.error_code) continue;
    const category = resolveDeviceErrorCategory(raw);
    if (category === 'disabled' || category === 'disconnected') {
      ignoredCount += 1;
      continue;
    }

    const meaning =
      raw.error_meaning?.trim() ||
      CODE_MEANINGS[raw.error_code] ||
      `Windows Device Manager reported status code ${raw.error_code}.`;
    const hint = raw.hardware_hint?.trim() || inferHardwareHint(raw.device_id);
    const classified: ClassifiedDeviceError = { ...raw, category, meaning, hint };

    if (category === 'driver_missing') missingDrivers.push(classified);
    else faults.push(classified);
  }

  return { faults, missingDrivers, ignoredCount };
}
