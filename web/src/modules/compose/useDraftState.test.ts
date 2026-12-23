import { act, renderHook } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { emptyDraft, type DraftAttachment } from "./composeApi";
import { useDraftState } from "./useDraftState";

const file = (fileName: string) => ({ kind: "upload", fileName }) as unknown as DraftAttachment;

describe("useDraftState (BUG-536)", () => {
  it("keeps both files when two uploads end together", () => {
    const { result } = renderHook(() => useDraftState());
    act(() => result.current.load(emptyDraft()));
    act(() => {
      // Both answers arrive before the window is drawn again.
      result.current.change((s) => ({ attachments: [...s.attachments, file("a.pdf")] }));
      result.current.change((s) => ({ attachments: [...s.attachments, file("b.pdf")] }));
      expect(result.current.latest()!.attachments).toHaveLength(2); // what a save sends right now
    });
    expect(result.current.state!.attachments.map((a) => a.fileName)).toEqual(["a.pdf", "b.pdf"]);
  });
});
