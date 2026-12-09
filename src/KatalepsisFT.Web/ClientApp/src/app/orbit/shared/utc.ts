// Copied from Katalepsis Rest/ClientApp/src/app/strategy-research/shared/utc.ts at commit 9847e4f.
/**
 * The API returns UTC DateTimes serialised without an offset ("2026-10-13T10:45:19.853").
 * Angular and moment would read those as local time, so every timestamp shown by this module goes
 * through `utc()` first. Values that already carry an offset (Z, +hh:mm) and date-only values are
 * returned unchanged.
 */
export function utc(value: string | null | undefined): string | undefined {
  if (!value) {
    return undefined;
  }
  const hasTime: boolean = /T\d{2}:\d{2}/.test(value) || /\d \d{2}:\d{2}/.test(value);
  const hasOffset: boolean = /(Z|[+-]\d{2}(:?\d{2})?)$/i.test(value);
  return hasTime && !hasOffset ? `${value.replace(' ', 'T')}Z` : value;
}
