import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router-dom";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { api } from "../api/client";
import { useMailbox } from "../store/mailbox";
import { MailboxSwitcher } from "./MailboxSwitcher";
import "../i18n";
import "../testCleanup";

const Where = () => { const l = useLocation(); return <output>{l.pathname + l.search}</output>; };

beforeEach(() => useMailbox.setState({ mailboxId: null }));
afterEach(() => vi.restoreAllMocks());

it.each([["TEAM@x.test", "g"], ["me@x.test", null], ["other@x.test", null]])("a link to the mailbox %s opens it when the person may (P-MAIL-27)", async (address, open) => {
  vi.spyOn(api, "get").mockResolvedValue([
    { id: "o", email: "me@x.test", name: "Me", kind: "own", canSendAs: true, canSendOnBehalf: false },
    { id: "g", email: "team@x.test", name: "Team", kind: "shared", canSendAs: true, canSendOnBehalf: false },
  ] as never);
  // Folded, too: on a phone the folder pane is closed when the link opens.
  render(<MemoryRouter initialEntries={[`/mail/inbox?mailbox=${encodeURIComponent(address)}`]}><QueryClientProvider client={new QueryClient()}><MailboxSwitcher collapsed /><Where /></QueryClientProvider></MemoryRouter>);
  await waitFor(() => expect(screen.getByRole("status").textContent).toBe("/mail/inbox"));
  expect(useMailbox.getState().mailboxId).toBe(open);
});
