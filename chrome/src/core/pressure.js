// Port of Ballast.Core.MemorySample.Pressure. chrome.system.memory only reports
// capacity and available bytes, so the commit-charge half of the Windows rule
// has no input here and only the available-memory thresholds apply.

export const Pressure = Object.freeze({ Normal: 1, Warning: 2, Critical: 4 });

export const WARNING_AVAILABLE = 0.12;
export const CRITICAL_AVAILABLE = 0.05;

export function pressureOf(memory) {
  const total = memory?.capacity ?? 0;
  if (!total) return Pressure.Normal;
  const available = (memory.availableCapacity ?? total) / total;
  if (available < CRITICAL_AVAILABLE) return Pressure.Critical;
  if (available < WARNING_AVAILABLE) return Pressure.Warning;
  return Pressure.Normal;
}

export function pressureLabel(pressure) {
  if (pressure === Pressure.Critical) return 'Fully cooked';
  if (pressure === Pressure.Warning) return 'Getting cooked';
  return 'Chillin';
}

export function pressureClass(pressure) {
  if (pressure === Pressure.Critical) return 'critical';
  if (pressure === Pressure.Warning) return 'warning';
  return 'normal';
}
