import type { DraftState } from "./composeApi";

/**
 * Saves of one compose window, one at a time. The draft's id and version are read when a save's turn comes: "Send" pressed while the
 * first save ran still knew no draft, saved a second one and sent that; the first stayed in Drafts as if the mail had not gone (BUG-532).
 */
export class DraftSaver {
  /** Something changed since the last save began. */
  dirty = false;
  version: number | null = null;
  private queue: Promise<unknown> = Promise.resolve();
  private discarded = false;

  constructor(
    private id: string | null,
    private readonly post: (id: string | null, version: number | null, state: DraftState) => Promise<{ id: string; version: number }>,
  ) {}

  /** Saves what `state` gives when its turn comes; the draft's id (null: nothing to save yet). */
  save(state: () => DraftState | null): Promise<string | null> {
    const run = this.queue.then(() => this.saveNow(state()));
    this.queue = run.catch(() => undefined);
    return run;
  }

  /** No save follows; the id of the draft to delete, also one whose first save was still running. */
  async discard(): Promise<string | null> {
    this.discarded = true;
    await this.queue;
    return this.id;
  }

  /** Before the window closes: false when the last changes could not be saved (they exist only in the window). */
  async finish(state: () => DraftState | null): Promise<boolean> {
    await this.queue;
    if (!this.dirty) return true;
    return this.save(state).then(() => true, () => false);
  }

  private async saveNow(s: DraftState | null): Promise<string | null> {
    if (!s || this.discarded || (!this.dirty && this.id)) return this.id;
    this.dirty = false;
    try {
      const d = await this.post(this.id, this.version, s);
      this.id = d.id;
      this.version = d.version;
    } catch (e) {
      this.dirty = true;
      throw e;
    }
    return this.id;
  }
}
