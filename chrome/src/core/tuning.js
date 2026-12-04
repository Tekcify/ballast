// The Chrome part of the shared tuning sheet (shared/tuning/tuning.json).
// tuning.json in this folder is a byte copy, checked by tests/tuning.test.js,
// so the extension needs no build step. Pure arithmetic: the same memory size
// and mode always give the same values as the desktop engines.

export const MODES = ['light', 'balanced', 'max'];

const GB = 1_073_741_824;

/**
 * Rounds to the rule's step. The tiny nudge makes an exact midpoint round up
 * here exactly as in the C#, Swift and Python copies.
 */
export function roundToStep(value, step) {
  const rounded = Math.floor(value / step + 0.5 + 1e-9) * step;
  return step < 1 ? Math.round(rounded * 1e6) / 1e6 : Math.round(rounded);
}

function number(value) {
  return String(Math.round(value * 10) / 10);
}

function modeReason(mode) {
  return `Set by ${mode[0].toUpperCase()}${mode.slice(1)} mode`;
}

/**
 * Every Chrome setting for a machine with `capacityBytes` of memory.
 * An unknown capacity gives each setting its minimum.
 * @returns {Record<string, {key, label, value, unit, display, why}>}
 */
export function derive(spec, capacityBytes, mode = 'balanced') {
  if (!MODES.includes(mode)) throw new Error(`unknown mode ${mode}`);
  const settings = spec?.chrome?.settings;
  if (!settings) throw new Error('tuning sheet has no chrome section');

  const ramGB = capacityBytes > 0 ? capacityBytes / GB : null;
  const result = {};
  for (const [key, rule] of Object.entries(settings)) {
    let value;
    let why;
    if (rule.kind === 'fixed') {
      value = rule.value[mode];
      why = modeReason(mode);
    } else if (rule.kind === 'share') {
      const factor = rule.factor[mode];
      const unit = rule.unit ? ` ${rule.unit}` : '';
      if (ramGB == null) {
        value = rule.min;
        why = `Memory size unknown, so the ${number(rule.min)}${unit} minimum`;
      } else {
        const basis = rule.basis === 'ramMB' ? ramGB * 1024 : ramGB;
        const raw = basis * factor;
        value = roundToStep(Math.min(Math.max(raw, rule.min), rule.max), rule.step);
        const memory = `your ${number(ramGB)} GB of memory`;
        why = rule.basis === 'ramMB'
          ? `${number(factor * 100)}% of ${memory}`
          : `${number(factor)}${unit} for each GB of ${memory}`;
        if (raw < rule.min) why += `, raised to the ${number(rule.min)}${unit} minimum`;
        else if (raw > rule.max) why += `, held at the ${number(rule.max)}${unit} maximum`;
      }
    } else {
      throw new Error(`${key}: unknown kind ${rule.kind}`);
    }
    result[key] = {
      key,
      label: rule.label,
      value,
      unit: rule.unit ?? '',
      display: rule.unit ? `${number(value)} ${rule.unit}` : number(value),
      why,
    };
  }
  return result;
}

/** Loads the bundled sheet inside the extension. */
export async function loadSpec() {
  const response = await fetch(chrome.runtime.getURL('src/core/tuning.json'));
  if (!response.ok) throw new Error(`tuning sheet failed to load: ${response.status}`);
  return response.json();
}
