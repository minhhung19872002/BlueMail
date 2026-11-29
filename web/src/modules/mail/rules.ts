// Outlook "Rules > Create rule" from a message: the filter editor opens with the condition filled in.

/** A search-language condition for a rule made from a message (values with spaces are quoted). */
export function ruleCriteria(kind: "from" | "subject", value: string): string {
  const v = value.replace(/"/g, "").replace(/\s+/g, " ").trim();
  if (!v) return "";
  return /\s/.test(v) ? `${kind}:"${v}"` : `${kind}:${v}`;
}

/** The subject without reply/forward prefixes, so the rule also matches the rest of the conversation. */
export function baseSubject(subject: string | null): string {
  return (subject ?? "").replace(/^\s*((re|fw|fwd|tr|aw|sv|vs)\s*:\s*)+/i, "").trim();
}

export const createRulePath = (criteria: string) => `/settings/filters?criteria=${encodeURIComponent(criteria)}`;
