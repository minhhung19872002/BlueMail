import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as client from "../../api/client";
import type { Me, MessageView } from "../../api/types";
import i18n from "../../i18n";
import { MeContext } from "../../session";
import { useMailbox } from "../../store/mailbox";
import * as settingsApi from "../settings/settingsApi";
import { ReadReceiptBanner } from "./ReadReceipt";
import "../../testCleanup";

vi.mock("../../config", () => ({ config: () => ({ apiBase: "" }) }));

window.matchMedia ??= ((q: string) => ({ matches: false, media: q, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as never;

afterEach(() => { vi.restoreAllMocks(); useMailbox.setState({ mailboxId: null }); });

function show(askedBy: string): ReturnType<typeof vi.spyOn> {
  vi.spyOn(settingsApi, "useSettings").mockReturnValue({ readReceipts: "ASK" } as never);
  const get = vi.spyOn(client.api, "get").mockImplementation((async () => [
    { address: "me@x.test", name: "Me", kind: "primary" }, { address: "alias@x.test", name: "Me", kind: "alias" }, { address: "sales@x.test", name: "Sales", kind: "shared" },
  ]) as typeof client.api.get);
  const m = { id: "1", readReceiptTo: askedBy, readReceiptSent: false, draft: false, authResults: null, from: { name: null, address: askedBy } } as unknown as MessageView;
  render(<QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={{ email: "me@x.test" } as unknown as Me}>
    <ReadReceiptBanner m={m} threadId="t" inSpam={false} /></MeContext.Provider></App></QueryClientProvider>);
  return get as never;
}

describe("the read receipt banner (BUG-687)", () => {
  it("asks about a colleague's request sent as a shared mailbox one may send as", async () => {
    show("sales@x.test");
    expect(await screen.findByText(i18n.t("mail.receipt.requested", { address: "sales@x.test" }))).toBeTruthy();
  }, 30_000);

  it("stays away for a request of one's own alias", async () => {
    const get = show("alias@x.test");
    await waitFor(() => expect(get).toHaveBeenCalled());
    await new Promise((r) => setTimeout(r, 50));
    expect(screen.queryByText(i18n.t("mail.receipt.requested", { address: "alias@x.test" }))).toBeNull();
  }, 30_000);
});
