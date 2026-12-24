import { afterEach, describe, expect, it, vi } from "vitest";
import { contactsApi, type Contact } from "./contactsApi";
import * as merge from "./MailMerge";

afterEach(() => vi.restoreAllMocks());

const contact = (n: number, withEmail: boolean) => ({ displayName: `C${n}`, emails: withEmail ? [{ value: `c${n}@x.test`, label: null }] : [] }) as unknown as Contact;

describe("mail merge targets", () => {
  it("come from the whole group: people without an address do not push others out unseen (BUG-645)", async () => {
    // 260 people without an address first, then 30 with one.
    const all = [...Array.from({ length: 260 }, (_, i) => contact(i, false)), ...Array.from({ length: 30 }, (_, i) => contact(1000 + i, true))];
    vi.spyOn(contactsApi, "list").mockImplementation((async (_q: string, _g: string, _o: boolean, page: number) => ({ items: all.slice((page - 1) * 50, page * 50), total: all.length, page, pageSize: 50 })) as never);
    expect(await merge.mergeTargets("g1")).toHaveLength(30);
  });

  it("stop once there are more than one merge takes", async () => {
    const list = vi.spyOn(contactsApi, "list").mockImplementation((async (_q: string, _g: string, _o: boolean, page: number) => ({ items: Array.from({ length: 50 }, (_, i) => contact(page * 100 + i, true)), total: 9999, page, pageSize: 50 })) as never);
    expect((await merge.mergeTargets("g1")).length).toBeGreaterThan(merge.MaxMerge);
    expect(list.mock.calls.length).toBe(3);
  });
});
