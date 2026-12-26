import { render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import "../../i18n";
import "../../testCleanup";
import { PdfPreview } from "./PdfPreview";

let numPages = 0;
vi.mock("pdfjs-dist/build/pdf.worker.min.mjs?url", () => ({ default: "" }));
vi.mock("pdfjs-dist", () => ({
  GlobalWorkerOptions: {},
  getDocument: () => ({
    promise: Promise.resolve({ numPages, getPage: async () => ({ getViewport: () => ({ width: 10, height: 10 }), render: () => ({ promise: Promise.resolve() }) }) }),
    destroy: async () => undefined,
  }),
}));

describe("PdfPreview", () => {
  it("says when only the first pages of a long file are shown (BUG-765)", async () => {
    numPages = 45;
    const { unmount } = render(<PdfPreview url="/long.pdf" />);
    expect(await screen.findByText(/first 30 of 45 pages/)).toBeTruthy();
    expect(document.querySelectorAll("canvas")).toHaveLength(30);
    unmount();
    numPages = 30;
    render(<PdfPreview url="/short.pdf" />);
    await waitFor(() => expect(document.querySelectorAll("canvas")).toHaveLength(30));
    await waitFor(() => expect(document.querySelector(".ant-spin")).toBeNull());
    expect(screen.queryByText(/first 30/)).toBeNull();
  }, 30_000);
});
