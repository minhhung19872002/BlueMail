import { ApiError } from "../../api/client";
import type { DraftState } from "../compose/composeApi";

export interface MergeTarget {
  displayName: string;
  email: string;
  /** The draft whose send got no answer: it may have gone, so it is asked for again instead of written anew. */
  draftId?: string;
}

interface MergeApi {
  save: (draftId: null, version: null, state: DraftState) => Promise<{ id: string }>;
  send: (draftId: string, body: { undoSeconds: number }) => Promise<unknown>;
  discard: (draftId: string) => Promise<unknown>;
}

const codeOf = (e: unknown) => (e instanceof ApiError ? e.code : "");

/**
 * One message per target. Returns those that did not get theirs, to try again with: sending again began with the first person, who got
 * the message twice, and one address the server refused kept everybody after it from getting theirs (BUG-542).
 */
export async function mergeSend(targets: MergeTarget[], message: (c: MergeTarget) => DraftState, api: MergeApi, sent: () => void): Promise<{ left: MergeTarget[]; error: unknown }> {
  const left: MergeTarget[] = [];
  let error: unknown = null;
  for (const [i, c] of targets.entries()) {
    let draftId = c.draftId;
    try {
      draftId ??= (await api.save(null, null, message(c))).id;
      await api.send(draftId, { undoSeconds: 10 });
    } catch (e) {
      const gone = c.draftId !== undefined && ["draft_not_found", "already_sending"].includes(codeOf(e));
      if (!gone) {
        error ??= e;
        const refused = e instanceof ApiError && e.status >= 400 && e.status < 500;
        if (refused && draftId) await api.discard(draftId).catch(() => undefined);
        left.push({ displayName: c.displayName, email: c.email, draftId: refused ? undefined : draftId });
        // 400: this message; anything else (daily limit, no connection) meets the next one too.
        if (e instanceof ApiError && e.status === 400) continue;
        left.push(...targets.slice(i + 1));
        break;
      }
    }
    sent();
  }
  return { left, error };
}
