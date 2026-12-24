import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import { UserPicker } from "./UserPicker";
import "../../testCleanup";

function Field() {
  const [value, setValue] = useState<string | undefined>();
  return (
    <>
      <UserPicker label="Person" value={value} onChange={setValue} />
      <output data-testid="picked">{value ?? ""}</output>
    </>
  );
}

afterEach(() => vi.restoreAllMocks());

describe("UserPicker", () => {
  it("offers people beyond the first page of a large organisation (BUG-601)", async () => {
    const everybody = Array.from({ length: 300 }, (_, i) => ({ id: `u${i}`, email: `person${String(i).padStart(3, "0")}@large.test` }));
    vi.spyOn(api, "get").mockImplementation((async (path: string) => {
      const p = new URL(path, "http://x").searchParams;
      const items = everybody.filter((u) => u.email.includes(p.get("search") ?? ""));
      return { items: items.slice(0, Number(p.get("pageSize"))), total: items.length, page: 1, pageSize: 50 };
    }) as typeof api.get);
    render(<QueryClientProvider client={new QueryClient()}><Field /></QueryClientProvider>);

    const input = screen.getByRole("combobox", { name: "Person" });
    fireEvent.mouseDown(input);
    fireEvent.change(input, { target: { value: "person299" } });
    await waitFor(() => expect(screen.getAllByText("person299@large.test").length).toBeGreaterThan(0), { timeout: 10_000 });
    fireEvent.click(screen.getAllByText("person299@large.test").at(-1)!);
    expect(screen.getByTestId("picked").textContent).toBe("u299");

    // Searching again keeps showing the address of the person chosen.
    fireEvent.change(input, { target: { value: "person001" } });
    await waitFor(() => expect(screen.getAllByText("person001@large.test").length).toBeGreaterThan(0), { timeout: 10_000 });
    expect(screen.getAllByText("person299@large.test").length).toBeGreaterThan(0);
    expect(screen.queryByText("u299", { selector: ".ant-select-selection-item" })).toBeNull();
  }, 30_000);
});
