import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, expect, it, vi } from "vitest";
import en from "../../i18n/locales/en.json";
import { composeApi } from "../compose/composeApi";
import { contactsApi } from "./contactsApi";
import { MailMerge } from "./MailMerge";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const sendButton = () => document.querySelector<HTMLButtonElement>(".ant-modal-footer .ant-btn-primary")!;

it("never offers to write to the people of the group chosen before", async () => {
  let fail: (e: Error) => void = () => undefined;
  vi.spyOn(contactsApi, "list").mockImplementation(((_q: string, group: string) => group === "a"
    ? Promise.resolve({ items: [{ displayName: "An", emails: [{ value: "an@x.test", label: null }] }], total: 1, page: 1, pageSize: 50 })
    : new Promise((_, reject) => { fail = reject; })) as unknown as typeof contactsApi.list);
  const page = (id: string) => <App><MailMerge groupId={id} groupName={id} /></App>;
  const { rerender } = render(page("a"));
  fireEvent.click(screen.getByText(en.mailMerge.button));
  await screen.findByText(/an@x\.test/);
  fireEvent.change(screen.getByLabelText(en.compose.subject), { target: { value: "Prices" } });
  expect(sendButton().disabled).toBe(false);
  fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-close")!);
  await waitFor(() => expect(document.querySelector(".ant-modal-footer")).toBeNull());

  rerender(page("b")); // another group; its people are still being read
  fireEvent.click(screen.getByText(en.mailMerge.button));
  await screen.findByLabelText(en.compose.subject);
  expect(screen.queryByText(/an@x\.test/)).toBeNull();
  expect(sendButton().disabled).toBe(true);
  // and they cannot be read: said, not left waiting
  fail(new Error("away"));
  expect(await screen.findByText(en.errors.actionFailed)).toBeTruthy();
  expect(sendButton().disabled).toBe(true);
}, 30_000);

it("says that some did not get theirs also after the page was left", async () => {
  vi.spyOn(contactsApi, "list").mockResolvedValue({ items: [{ displayName: "An", emails: [{ value: "an@x.test", label: null }] }], total: 1, page: 1, pageSize: 50 } as never);
  let fail: (e: Error) => void = () => undefined;
  vi.spyOn(composeApi, "in").mockReturnValue({ save: () => new Promise((_, reject) => { fail = reject; }) } as never);
  const page = (merge: boolean) => <App>{merge ? <MailMerge groupId="a" groupName="a" /> : null}</App>;
  const { rerender } = render(page(true));
  fireEvent.click(screen.getByText(en.mailMerge.button));
  await screen.findByText(/an@x\.test/);
  fireEvent.change(screen.getByLabelText(en.compose.subject), { target: { value: "Prices" } });
  fireEvent.click(sendButton());
  await waitFor(() => expect(composeApi.in).toHaveBeenCalled());
  rerender(page(false));
  fail(new Error("away"));
  await waitFor(() => expect(document.querySelector(".ant-message-notice")).toBeTruthy());
}, 30_000);
