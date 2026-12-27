import { lazy, Suspense, useEffect, useMemo, useState } from "react";
import { Navigate, Route, Routes } from "react-router-dom";
import { App as AntApp, ConfigProvider, Result, Spin } from "antd";
import enUS from "antd/locale/en_US";
import viVN from "antd/locale/vi_VN";
import type { Locale } from "antd/es/locale";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { api } from "./api/client";
import type { Me } from "./api/types";
import { currentUser, signIn } from "./auth/auth";
import { offlineMail } from "./offline/instance";
import { directionOf, pickLanguage } from "./i18n";
import { antdTheme, applyCssVariables, type Mode } from "./theme/tokens";
import { useUi } from "./store/ui";
import { MeContext } from "./session";
import { dayHalfCells, startWeekOn, writeDayHalves } from "./picker";
import { AppShell } from "./layout/AppShell";
import { ProfileFailure } from "./layout/ProfileFailure";
import { FocusReturn } from "./layout/FocusReturn";
import { IconNames } from "./layout/IconNames";
import { UnhandledFailures } from "./layout/UnhandledFailures";
import { PartBoundary } from "./layout/PartBoundary";
import { MailboxPage } from "./modules/mail/MailboxPage";

// Pages other than the mailbox load on demand (smaller first download, PROMPT 8.2).
const SessionsPage = lazy(() => import("./modules/settings/SessionsPage").then((m) => ({ default: m.SessionsPage })));
const SignaturesPage = lazy(() => import("./modules/settings/SignaturesPage").then((m) => ({ default: m.SignaturesPage })));
const FiltersPage = lazy(() => import("./modules/settings/FiltersPage").then((m) => ({ default: m.FiltersPage })));
const StoragePage = lazy(() => import("./modules/settings/StoragePage").then((m) => ({ default: m.StoragePage })));
const VacationPage = lazy(() => import("./modules/settings/VacationPage").then((m) => ({ default: m.VacationPage })));
const ForwardingPage = lazy(() => import("./modules/settings/ForwardingPage").then((m) => ({ default: m.ForwardingPage })));
const CalendarPage = lazy(() => import("./modules/calendar/CalendarPage").then((m) => ({ default: m.CalendarPage })));
const TasksPage = lazy(() => import("./modules/tasks/TasksPage").then((m) => ({ default: m.TasksPage })));
const ContactsPage = lazy(() => import("./modules/contacts/ContactsPage").then((m) => ({ default: m.ContactsPage })));
const SettingsPage = lazy(() => import("./modules/settings/SettingsPage").then((m) => ({ default: m.SettingsPage })));
const AdminConsole = lazy(() => import("./modules/admin/AdminConsole").then((m) => ({ default: m.AdminConsole })));
const ConfidentialPage = lazy(() => import("./modules/mail/ConfidentialPage").then((m) => ({ default: m.ConfidentialPage })));

// Vite may hand over the CommonJS build of antd/locale wrapped in { default } (seen: dialogs in English for vi).
const unwrap = (m: Locale): Locale => (m as Locale & { default?: Locale }).default ?? m;
const withDayHalves = (l: Locale): Locale => ({ ...l, DatePicker: l.DatePicker && { ...l.DatePicker, lang: { ...l.DatePicker.lang, ...dayHalfCells } } });
const antdLocales = { en: withDayHalves(unwrap(enUS)), vi: withDayHalves(unwrap(viVN)) } as const;

function useSystemDark(): boolean {
  const query = "(prefers-color-scheme: dark)";
  const [dark, setDark] = useState(() => window.matchMedia(query).matches);
  useEffect(() => {
    const mq = window.matchMedia(query);
    const on = (e: MediaQueryListEvent) => setDark(e.matches);
    mq.addEventListener("change", on);
    return () => mq.removeEventListener("change", on);
  }, []);
  return dark;
}

function Authenticated() {
  const { i18n } = useTranslation();
  const me = useQuery({ queryKey: ["me"], queryFn: () => api.get<Me>("/api/v1/me") });

  useEffect(() => {
    if (!me.data) return;
    void i18n.changeLanguage(pickLanguage([me.data.locale]));
    startWeekOn(me.data.weekStart ?? 1);
    writeDayHalves(me.data.locale);
  }, [me.data, i18n]);

  if (me.isPending) return <Spin fullscreen />;
  if (me.isError || !me.data) return <ProfileFailure error={me.error} />;

  return (
    <MeContext.Provider value={me.data}>
      <Suspense fallback={<Spin fullscreen />}>
      <Routes>
        <Route element={<AppShell />}>
          <Route path="/" element={<Navigate to="/mail/inbox" replace />} />
          <Route path="/mail/label/:labelId" element={<MailboxPage />} />
          <Route path="/mail/folder/:folderId" element={<MailboxPage />} />
          <Route path="/mail/:label" element={<MailboxPage />} />
          <Route path="/settings/sessions" element={<SessionsPage />} />
          <Route path="/settings/signatures" element={<SignaturesPage />} />
          <Route path="/settings/filters" element={<FiltersPage />} />
          <Route path="/settings/vacation" element={<VacationPage />} />
          <Route path="/settings/storage" element={<StoragePage />} />
          <Route path="/settings/forwarding" element={<ForwardingPage />} />
          <Route path="/settings" element={<SettingsPage />} />
          <Route path="/contacts" element={<ContactsPage />} />
          <Route path="/calendar" element={<CalendarPage />} />
          <Route path="/tasks" element={<TasksPage />} />
          <Route path="/admin" element={<AdminConsole />} />
          <Route path="/admin/:section" element={<AdminConsole />} />
          <Route path="*" element={<Navigate to="/mail/inbox" replace />} />
        </Route>
      </Routes>
      </Suspense>
    </MeContext.Provider>
  );
}

function AuthGate() {
  const { i18n } = useTranslation();
  const [state, setState] = useState<"checking" | "in" | "redirecting" | "failed">("checking");
  useEffect(() => {
    // Offline (D32): with no connection the copy on this device opens the app; it was this person's last session.
    const fromCopy = async () => {
      if (!(await offlineMail.unlock())) return false;
      offlineMail.setOffline(true);
      setState("in");
      return true;
    };
    (navigator.onLine ? currentUser() : Promise.reject(new TypeError("offline")))
      .then(async (u) => {
        if (u) {
          setState("in");
          return;
        }
        setState("redirecting");
        await offlineMail.endSession(); // the server says this browser's session is over: so is its offline copy (D32)
        return signIn(i18n.language);
      })
      .catch(async (e: unknown) => {
        if (!(e instanceof TypeError && (await fromCopy()))) setState("failed");
      });
  }, [i18n.language]);
  if (state === "failed") return <Result status="error" title={i18n.t("auth.unreachable")} />;
  return state === "in" ? <Authenticated /> : <Spin fullscreen />;
}

export function App() {
  const { i18n } = useTranslation();
  const preference = useUi((s) => s.theme);
  const density = useUi((s) => s.density);
  const systemDark = useSystemDark();
  const mode: Mode = preference === "system" ? (systemDark ? "dark" : "light") : preference;
  const lang = i18n.language as keyof typeof antdLocales;
  const dir = directionOf(i18n.language);

  useEffect(() => applyCssVariables(mode), [mode]);
  useEffect(() => {
    document.documentElement.lang = i18n.language;
    document.documentElement.dir = dir;
  }, [i18n.language, dir]);

  const themeConfig = useMemo(() => antdTheme(mode, density), [mode, density]);

  return (
    <ConfigProvider theme={themeConfig} locale={antdLocales[lang] ?? enUS} direction={dir}>
      <AntApp>
        <UnhandledFailures />
        <IconNames />
        <FocusReturn />
        <PartBoundary>
        <Suspense fallback={<Spin fullscreen />}>
        <Routes>
          <Route path="/c/:token" element={<ConfidentialPage />} />
          <Route path="*" element={<AuthGate />} />
        </Routes>
        </Suspense>
        </PartBoundary>
      </AntApp>
    </ConfigProvider>
  );
}
