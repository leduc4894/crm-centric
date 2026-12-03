// Keep this list aligned with the ingress positive-leap-second table.
const leapDays = new Set(['1972-06-30','1972-12-31','1973-12-31','1974-12-31','1975-12-31','1976-12-31','1977-12-31','1978-12-31','1979-12-31','1981-06-30','1982-06-30','1983-06-30','1985-06-30','1987-12-31','1989-12-31','1990-12-31','1992-06-30','1993-06-30','1994-06-30','1995-12-31','1997-06-30','1998-12-31','2005-12-31','2008-12-31','2012-06-30','2015-06-30','2016-12-31']);

// Ingress accepts RFC 3339 offsets up to 23:59 and arbitrary fractional
// precision. JavaScript Date cannot represent all of those timestamps.
export function validEventTimestamp(value: unknown): value is string {
  if (typeof value !== 'string') return false;
  const m = /^(\d{4})-(\d{2})-(\d{2})[Tt](\d{2}):(\d{2}):(\d{2})(?:\.\d+)?(?:[Zz]|([+-])(\d{2}):(\d{2}))$/.exec(value);
  if (!m) return false;
  const [year, month, day, hour, minute, second] = m.slice(1, 7).map(Number) as [number, number, number, number, number, number];
  const oh = Number(m[8] ?? 0), om = Number(m[9] ?? 0);
  if (!year || month < 1 || month > 12 || day < 1 || hour > 23 || minute > 59 || second > 60 || oh > 23 || om > 59) return false;
  const local = new Date(0);
  local.setUTCFullYear(year, month - 1, day);
  local.setUTCHours(hour, minute, Math.min(second, 59), 0);
  if (local.getUTCFullYear() !== year || local.getUTCMonth() !== month - 1 || local.getUTCDate() !== day) return false;
  if (second !== 60) return true;
  local.setUTCMinutes(local.getUTCMinutes() - (m[7] === '-' ? -1 : 1) * (oh * 60 + om));
  return local.getUTCFullYear() >= 1 && local.getUTCFullYear() <= 9999 && local.getUTCHours() === 23 && local.getUTCMinutes() === 59 && leapDays.has(local.toISOString().slice(0, 10));
}
