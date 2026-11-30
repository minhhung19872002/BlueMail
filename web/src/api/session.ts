import { config } from "../config";

/** bff mode (docs/13 3.3): whether BlueMail's session cookie still signs this browser in. */
export async function hasServerSession(): Promise<boolean> {
  const res = await fetch(config().apiBase + "/api/v1/me", { headers: { Accept: "application/json" } });
  return res.ok;
}
