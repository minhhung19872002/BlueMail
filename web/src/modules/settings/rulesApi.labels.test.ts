import { afterEach, expect, it, vi } from "vitest";
import { useMailbox } from "../../store/mailbox";
import { ownLabels } from "./rulesApi";

vi.mock("../../config", () => ({ config: () => ({ apiBase: "" }) }));

afterEach(() => { vi.unstubAllGlobals(); useMailbox.setState({ mailboxId: null }); });

it("a filter names labels of the own mailbox, also while a shared one is open (BUG-683)", async () => {
  const asked: string[] = [];
  vi.stubGlobal("fetch", vi.fn(async (url: string) => {
    asked.push(url);
    return new Response(JSON.stringify({ success: true, data: { labels: [] } }), { status: 200, headers: { "Content-Type": "application/json" } });
  }));
  useMailbox.setState({ mailboxId: "box" });
  await ownLabels.queryFn();
  expect(asked).toEqual(["/api/v1/mail/labels"]);
});
