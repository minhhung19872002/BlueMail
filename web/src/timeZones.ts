/**
 * Chrome lists some zones by names given up long ago: "Asia/Saigon" and not "Asia/Ho_Chi_Minh", so typing the city's name found
 * nothing, and it leaves UTC out (BUG-727).
 */
const current: Record<string, string> = {
  "Asia/Saigon": "Asia/Ho_Chi_Minh", "Asia/Calcutta": "Asia/Kolkata", "Asia/Katmandu": "Asia/Kathmandu", "Asia/Rangoon": "Asia/Yangon",
  "Europe/Kiev": "Europe/Kyiv", "Atlantic/Faeroe": "Atlantic/Faroe", "America/Buenos_Aires": "America/Argentina/Buenos_Aires",
  "America/Godthab": "America/Nuuk", "Pacific/Truk": "Pacific/Chuuk", "Pacific/Ponape": "Pacific/Pohnpei",
};

/** The zones to choose from; the value is what is saved, the label can be searched with spaces ("ho chi minh"). */
export function timeZoneOptions(): { value: string; label: string }[] {
  const intl = Intl as unknown as { supportedValuesOf?: (k: string) => string[] };
  const known = intl.supportedValuesOf ? intl.supportedValuesOf("timeZone")
    : ["Asia/Ho_Chi_Minh", "Asia/Tokyo", "Asia/Shanghai", "Asia/Bangkok", "Europe/Warsaw"];
  return [...new Set(["UTC", ...known.map((z) => current[z] ?? z)])].sort().map((z) => ({ value: z, label: z.replaceAll("_", " ") }));
}

/** For the select's `filterOption`: by the name with spaces, or as it is written ("Ho_Chi_Minh"). */
export const matchesTimeZone = (typed: string, option?: { value: string }) =>
  !!option && option.value.replaceAll("_", " ").toLowerCase().includes(typed.trim().replaceAll("_", " ").toLowerCase());
