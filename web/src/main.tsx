import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { BrowserRouter } from "react-router-dom";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import "./i18n";
import "./styles.css";
import { loadConfig } from "./config";
import { App } from "./App";

const queryClient = new QueryClient({
  // offlineFirst: a request is made even when the browser says it is offline, so the offline copy (D32) can answer it;
  // only retries wait for the connection.
  defaultOptions: {
    queries: { retry: 1, refetchOnWindowFocus: false, staleTime: 30_000, networkMode: "offlineFirst" },
    mutations: { networkMode: "offlineFirst" },
  },
});

void loadConfig().then(() => {
  createRoot(document.getElementById("root")!).render(
    <StrictMode>
      <QueryClientProvider client={queryClient}>
        <BrowserRouter future={{ v7_startTransition: true, v7_relativeSplatPath: true }}>
          <App />
        </BrowserRouter>
      </QueryClientProvider>
    </StrictMode>,
  );
});

// PWA (Phase 13): installable, the shell opens offline. Only in built versions: the dev server must not be cached.
if (import.meta.env.PROD && "serviceWorker" in navigator) {
  window.addEventListener("load", () => void navigator.serviceWorker.register("/sw.js"));
}
