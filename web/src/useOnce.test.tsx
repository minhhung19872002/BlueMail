import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { useOnce } from "./useOnce";
import "./testCleanup";

function Save({ work }: { work: () => Promise<unknown> }) {
  const [busy, once] = useOnce();
  return <button type="button" data-busy={busy} onClick={() => void once(work).catch(() => undefined)}>{"x"}</button>;
}

describe("useOnce", () => {
  it("ignores a second click while the first is saved, and works again afterwards, also after a failure (BUG-638)", async () => {
    let end: (e?: Error) => void = () => undefined;
    const work = vi.fn(() => new Promise<void>((ok, no) => { end = (e) => (e ? no(e) : ok()); }));
    render(<Save work={work} />);
    const button = screen.getByText("x");
    fireEvent.click(button);
    fireEvent.click(button);
    expect(work).toHaveBeenCalledTimes(1);
    expect(button.dataset.busy).toBe("true");
    end(new Error("refused"));
    await waitFor(() => expect(button.dataset.busy).toBe("false"));
    fireEvent.click(button);
    expect(work).toHaveBeenCalledTimes(2);
  });
});
