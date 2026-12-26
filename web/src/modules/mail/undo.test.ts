import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import { useMailbox } from "../../store/mailbox";
import { actUndoable, dropAction, forgetUndo, inverseOf, useUndo } from "./undo";

beforeEach(() => forgetUndo());
afterEach(() => { vi.restoreAllMocks(); useMailbox.setState({ mailboxId: null }); });

describe("inverseOf", () => {
  it("takes back what Outlook's Undo takes back", () => {
    expect(inverseOf({ action: "trash", threadIds: ["t"] })).toMatchObject({ action: "untrash", threadIds: ["t"] });
    expect(inverseOf({ action: "archive", messageIds: ["m"] })).toMatchObject({ action: "moveToInbox", messageIds: ["m"] });
    expect(inverseOf({ action: "snooze", threadIds: ["t"], snoozeUntil: "2027-01-01T00:00:00Z" })).toMatchObject({ action: "unsnooze" });
    expect(inverseOf({ action: "pin", threadIds: ["t"] })).toMatchObject({ action: "unpin" });
    expect(inverseOf({ action: "addLabel", threadIds: ["t"], labelId: "a" })).toMatchObject({ action: "removeLabel", labelId: "a" });
  });

  it("moves back to the list it was moved from, and says no when there is none", () => {
    expect(inverseOf({ action: "moveTo", threadIds: ["t"], labelId: "to", fromLabelId: "from" })).toMatchObject({ action: "moveTo", labelId: "from", fromLabelId: "to" });
    expect(inverseOf({ action: "moveTo", threadIds: ["t"], labelId: "to" })).toBeNull();
    expect(inverseOf({ action: "deleteForever", threadIds: ["t"] })).toBeNull();
    expect(inverseOf({ action: "reportPhishing", threadIds: ["t"] })).toBeNull();
  });
});

it("a drop on a system list does what that list's own command does", () => {
  expect(["STARRED", "IMPORTANT", "TRASH", "SPAM", "INBOX", null].map((onto) => dropAction(onto, "INBOX"))).toEqual(["star", "important", "trash", "spam", "moveToInbox", "addLabel"]);
  expect(dropAction("INBOX", "SPAM")).toBe("notSpam"); // it teaches the filter
  expect(dropAction("INBOX", "TRASH")).toBe("untrash"); // only what is in Trash, not the rest of the conversation
});

describe("the action to take back", () => {
  const back = () => useUndo.getState().back?.request;

  it("is the last one the person did, though an earlier one ended later", async () => {
    const ends: (() => void)[] = [];
    vi.spyOn(api, "post").mockImplementation((() => new Promise((r) => ends.push(() => r({})))) as unknown as typeof api.post);
    const first = actUndoable({ action: "archive", threadIds: ["t1"] });
    const second = actUndoable({ action: "trash", threadIds: ["t2"] });
    ends[1]!(); await second;
    ends[0]!(); await first;
    expect(back()).toMatchObject({ action: "untrash", threadIds: ["t2"] });
  });

  it("is not one that failed, and is nothing after one that cannot be taken back", async () => {
    const post = vi.spyOn(api, "post").mockResolvedValue({} as never);
    await actUndoable({ action: "star", threadIds: ["t1"] });
    post.mockRejectedValueOnce(new Error("no"));
    await expect(actUndoable({ action: "trash", threadIds: ["t2"] })).rejects.toThrow("no");
    expect(back()).toMatchObject({ action: "unstar", threadIds: ["t1"] });
    await actUndoable({ action: "deleteForever", threadIds: ["t3"] });
    expect(back()).toBeUndefined();
  });

  it("remembers the mailbox it was done in", async () => {
    vi.spyOn(api, "post").mockResolvedValue({} as never);
    useMailbox.setState({ mailboxId: "shared" });
    await actUndoable({ action: "trash", threadIds: ["t1"] });
    expect(useUndo.getState().back?.mailboxId).toBe("shared");
  });
});
