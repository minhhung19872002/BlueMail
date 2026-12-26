import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { pickerFormats } from "../../picker";
import "../../i18n";
import en from "../../i18n/locales/en.json";
import "../../testCleanup";
import { rulesApi, rulesKeys, type Vacation } from "./rulesApi";
import { VacationPage } from "./VacationPage";

window.matchMedia ??= ((q: string) => ({ matches: false, media: q, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;
vi.mock("../compose/LazyMailEditor", () => ({ MailEditor: ({ initialHtml }: { initialHtml: string }) => <p>{initialHtml}</p> }));
vi.mock("../../session", async (original) => ({ ...(await original<typeof import("../../session")>()), useUserFormat: () => ({ locale: "en", timeZone: "Asia/Ho_Chi_Minh", hourCycle: "h23" }),
  usePickerFormats: () => pickerFormats({ locale: "en", hourCycle: "h23" }) }));

const away: Vacation = {
  enabled: true, startAt: "2026-12-01T17:00:00Z", endAt: "2026-12-10T16:59:59Z", subject: "Away", html: "<p>new text</p>", onlyContacts: false, onlyOrganization: true,
  externalHtml: null, blockCalendar: true, declineInvitations: true,
};
const show = (cached?: Vacation) => {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  if (cached) qc.setQueryData(rulesKeys.vacation, cached);
  return render(<QueryClientProvider client={qc}><App><VacationPage /></App></QueryClientProvider>);
};

describe("VacationPage", () => {
  afterEach(() => vi.restoreAllMocks());

  it("without dates it does not keep the options that need them (BUG-665)", async () => {
    vi.spyOn(rulesApi, "vacation").mockResolvedValue(away);
    const save = vi.spyOn(rulesApi, "saveVacation").mockResolvedValue(true);
    const { container } = show();
    await screen.findByText(en.vacation.save);
    fireEvent.click(container.querySelectorAll(".ant-picker-clear")[1]!);
    fireEvent.click(screen.getByText(en.vacation.save));
    await waitFor(() => expect(save).toHaveBeenCalled());
    expect(save.mock.calls[0]![0]).toMatchObject({ endAt: null, blockCalendar: false, declineInvitations: false });
  }, 30_000);

  it("starts from what the server has now, not from an older copy (BUG-665)", async () => {
    vi.spyOn(rulesApi, "vacation").mockResolvedValue(away);
    show({ ...away, html: "<p>old text</p>" });
    expect(await screen.findByText("<p>new text</p>")).toBeTruthy();
    expect(screen.queryByText("<p>old text</p>")).toBeNull();
  }, 30_000);
});
