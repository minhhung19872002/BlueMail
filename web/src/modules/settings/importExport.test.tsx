import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import en from "../../i18n/locales/en.json";
import { ExportsTable, ImapImportForm, ImportJobsTable, type DataExport, type ImportJob } from "./importExport";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

vi.mock("../../session", () => ({ useUserFormat: () => ({ locale: "en", timeZone: "UTC", hourCycle: null }) }));

afterEach(() => vi.restoreAllMocks());

describe("ImapImportForm (BUG-674)", () => {
  it("wants a new test after another provider is chosen", async () => {
    vi.spyOn(api, "post").mockImplementation((async () => ({ ok: true, error: null, folders: 3, messages: 5, gmail: false })) as typeof api.post);
    render(<QueryClientProvider client={new QueryClient()}><App><ImapImportForm onStart={async () => undefined} /></App></QueryClientProvider>);
    fireEvent.change(screen.getByLabelText(en.import.host), { target: { value: "imap.old.test" } });
    fireEvent.change(screen.getByLabelText(en.import.username), { target: { value: "me@old.test" } });
    fireEvent.change(screen.getByLabelText(en.import.password), { target: { value: "x" } });
    fireEvent.click(screen.getByText(en.import.test));
    const start = screen.getByText(en.import.start).closest("button")!;
    await waitFor(() => expect(start.disabled).toBe(false), { timeout: 10_000 });
    fireEvent.mouseDown(screen.getByRole("combobox", { name: en.import.provider }));
    fireEvent.click(await screen.findByText("Yahoo"));
    expect((screen.getByLabelText(en.import.host) as HTMLInputElement).value).toBe("imap.mail.yahoo.com");
    await waitFor(() => expect(start.disabled).toBe(true));
  }, 30_000);
});

it("an empty field is said at the field, not as a failure of the page", async () => {
  const post = vi.spyOn(api, "post");
  render(<QueryClientProvider client={new QueryClient()}><App><ImapImportForm onStart={async () => undefined} /></App></QueryClientProvider>);
  fireEvent.click(screen.getByText(en.import.test));
  await waitFor(() => expect(document.querySelectorAll(".ant-form-item-explain-error").length).toBeGreaterThan(0), { timeout: 10_000 });
  await act(() => new Promise((r) => setTimeout(r, 100)));
  expect(screen.queryByText(en.errors.generic)).toBeNull();
  expect(post).not.toHaveBeenCalled();
}, 30_000);

it("a test that ends after the form was changed says nothing about what is in it now", async () => {
  let done: (r: object) => void = () => undefined;
  vi.spyOn(api, "post").mockImplementation((() => new Promise((r) => { done = r as typeof done; })) as typeof api.post);
  render(<QueryClientProvider client={new QueryClient()}><App><ImapImportForm onStart={async () => undefined} /></App></QueryClientProvider>);
  fireEvent.change(screen.getByLabelText(en.import.host), { target: { value: "imap.old.test" } });
  fireEvent.change(screen.getByLabelText(en.import.username), { target: { value: "me@old.test" } });
  fireEvent.change(screen.getByLabelText(en.import.password), { target: { value: "x" } });
  fireEvent.click(screen.getByText(en.import.test));
  await waitFor(() => expect(api.post).toHaveBeenCalled(), { timeout: 10_000 });
  fireEvent.change(screen.getByLabelText(en.import.username), { target: { value: "other@old.test" } });
  await act(async () => { done({ ok: true, error: null, folders: 3, messages: 5, gmail: false }); await new Promise((r) => setTimeout(r, 50)); });
  expect(document.querySelector(".ant-alert-success")).toBeNull();
  expect(screen.getByText(en.import.start).closest("button")!.disabled).toBe(true);
}, 30_000);

it("names an eDiscovery export as the server calls it", async () => {
  // ExportKind.EDiscovery → EnumNames.ToUpperSnake: a "_" only after a small letter.
  const row = { id: "e", kind: "EDISCOVERY", subject: null, query: null, format: "ZIP", status: "QUEUED", total: 0, done: 0, sizeBytes: 0, sha256: null, error: null, createdAt: "2026-12-01T00:00:00Z", finishedAt: null, expiresAt: null } as DataExport;
  render(<QueryClientProvider client={new QueryClient()}><App><ExportsTable queryKey={["x"]} load={async () => [row]} /></App></QueryClientProvider>);
  expect(await screen.findByText("eDiscovery")).toBeTruthy();
}, 30_000);

it("says in words why an import failed, also for a reason without a text of its own", async () => {
  const job = (id: string, error: string) => ({ id, userId: "u", userEmail: null, source: "M365", host: null, username: `${id}@x.test`, fileName: null, status: "FAILED", total: 0, imported: 0, skipped: 0, failed: 0,
    currentFolder: null, error, createdAt: "2026-12-01T00:00:00Z", finishedAt: null, batchId: null }) as ImportJob;
  render(<QueryClientProvider client={new QueryClient()}><App><ImportJobsTable queryKey={["y"]} load={async () => [job("a", "import_auth_failed"), job("b", "migration_access_denied"), job("c", "migration_connection_not_found")]} /></App></QueryClientProvider>);
  await screen.findByText(en.importErrors.import_auth_failed);
  const texts = [...document.querySelectorAll(".ant-typography-danger")].map((x) => x.textContent);
  expect(texts).toEqual([en.importErrors.import_auth_failed, en.cloudMigration.err.migration_access_denied, en.importErrors.import_failed]);
}, 30_000);
