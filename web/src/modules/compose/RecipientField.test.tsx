import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Recipient } from "./compose";
import { composeApi, type Suggestion } from "./composeApi";
import { RecipientField } from "./RecipientField";
import "../../testCleanup";

function Field() {
  const [value, setValue] = useState<Recipient[]>([]);
  return (
    <>
      <RecipientField label="To" field="to" value={value} onChange={setValue} ourDomains={["bluemail.test"]} onMovedIn={() => {}} />
      <output data-testid="chips">{value.map((r) => r.address).join(",")}</output>
    </>
  );
}

afterEach(() => vi.restoreAllMocks());

describe("RecipientField", () => {
  it("an answer for an earlier address does not swallow the next typed one (BUG-130)", async () => {
    // The suggestions asked for the first address come back only after it became a chip and the second one is typed.
    let answerFirst: (s: Suggestion[]) => void = () => {};
    const suggest = vi.spyOn(composeApi, "suggest").mockImplementation((q: string) =>
      q.startsWith("minh") ? new Promise<Suggestion[]>((resolve) => { answerFirst = resolve; }) : new Promise<Suggestion[]>(() => {}));
    render(<Field />);
    const input = screen.getByRole("combobox", { name: "To" });

    fireEvent.change(input, { target: { value: "minh.jensen@bluemail.test" } });
    await waitFor(() => expect(suggest).toHaveBeenCalledWith("minh.jensen@bluemail.test"));
    fireEvent.keyDown(input, { key: "Enter" });
    expect(screen.getByTestId("chips").textContent).toBe("minh.jensen@bluemail.test");

    fireEvent.change(input, { target: { value: "nguon@doitac.test" } });
    await act(async () => answerFirst([{ address: "minh.jensen@bluemail.test", name: "Minh Jensen", kind: "user" } as Suggestion]));
    fireEvent.keyDown(input, { key: "Enter" });
    expect(screen.getByTestId("chips").textContent).toBe("minh.jensen@bluemail.test,nguon@doitac.test");
  });
});
