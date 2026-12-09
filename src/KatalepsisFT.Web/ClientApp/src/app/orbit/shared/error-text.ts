// Copied from Katalepsis Rest/ClientApp/src/app/strategy-research/shared/error-text.ts at commit 9847e4f.
/** Titles ASP.NET puts on ProblemDetails when it has nothing specific to say. */
const GENERIC_TITLES: string[] = [
  'not found',
  'one or more validation errors occurred.',
  'bad request',
  'conflict',
];

/**
 * The reason text carried by an API error body, or null when there is none worth showing:
 * a plain string, a list of strings, or ProblemDetails (`errors` first, then `detail`, then a
 * `title` that is not one of the generic ASP.NET ones).
 */
export function messageFromBody(body: unknown): string | null {
  if (typeof body === 'string') {
    return body.trim() ? body : null;
  }
  if (Array.isArray(body)) {
    return body.length ? body.map(String).join(' ') : null;
  }
  if (!body || typeof body !== 'object') {
    return null;
  }
  const record: Record<string, unknown> = body as Record<string, unknown>;
  const errors: unknown = record['errors'];
  if (errors && typeof errors === 'object') {
    const text: string = Object.values(errors as Record<string, unknown>)
      .flat()
      .map(String)
      .join(' ');
    if (text) {
      return text;
    }
  }
  for (const key of ['detail', 'message']) {
    const value: unknown = record[key];
    if (typeof value === 'string' && value.trim()) {
      return value;
    }
  }
  const title: unknown = record['title'];
  if (
    typeof title === 'string' &&
    title.trim() &&
    !GENERIC_TITLES.includes(title.trim().toLowerCase())
  ) {
    return title;
  }
  return null;
}
