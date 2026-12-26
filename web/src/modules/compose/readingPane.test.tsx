import { act, render } from "@testing-library/react";
import { MemoryRouter, useNavigate, type NavigateFunction } from "react-router-dom";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { useCompose } from "./composeStore";
import { setReadingPane, usePaneCompose } from "./readingPane";
import "../../testCleanup";

window.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as unknown as typeof ResizeObserver;

let shown: ReturnType<typeof usePaneCompose>;
let go: NavigateFunction;
function Probe() {
  shown = usePaneCompose(useCompose((s) => s.windows));
  go = useNavigate();
  return null;
}
const pane = (width: number, height = 600) => {
  const el = document.createElement("div");
  vi.spyOn(el, "getBoundingClientRect").mockReturnValue({ top: 200, left: 700, width, height } as DOMRect);
  act(() => setReadingPane(el));
};
const write = () => { act(() => useCompose.getState().open({ initial: null })); return useCompose.getState().windows.at(-1)!.key; };
const down = () => useCompose.getState().windows.filter((w) => w.minimized).map((w) => w.key);

beforeEach(() => { render(<MemoryRouter initialEntries={["/mail/inbox"]}><Probe /></MemoryRouter>); });
afterEach(() => { act(() => { useCompose.setState({ windows: [] }); setReadingPane(null); }); vi.restoreAllMocks(); });

it("a message is written in the reading pane, a second one puts the first down and a click brings it back", () => {
  pane(600);
  const a = write();
  expect(shown).toEqual({ key: a, box: { top: 200, left: 700, width: 600, height: 600 } });
  const b = write();
  expect(shown.key).toBe(b);
  expect(down()).toEqual([a]);
  act(() => useCompose.getState().update(a, { minimized: false }));
  expect(shown.key).toBe(a);
  expect(down()).toEqual([b]);
});

it("without a pane, or with a small one, messages stand side by side as before", () => {
  const a = write();
  write();
  expect(shown).toEqual({ key: null, box: null });
  expect(down()).toEqual([]);
  act(() => useCompose.setState((s) => ({ windows: s.windows.filter((w) => w.key === a) })));
  pane(300);
  expect(shown.box).toBeNull();
});

it("one taken out into its own window or put on the full screen leaves the pane alone", () => {
  pane(600);
  const a = write();
  act(() => useCompose.getState().update(a, { floating: true }));
  expect(shown.key).toBeNull();
  const b = write();
  expect(shown.key).toBe(b);
  expect(down()).toEqual([]);
});

it("opening a message of the list shows it, also the one that is open already; other moves leave the writing", () => {
  pane(600);
  const a = write();
  act(() => { void go("/mail/inbox?f=unread"); });
  expect(down()).toEqual([]);
  act(() => { void go("/mail/inbox?t=1"); });
  expect(down()).toEqual([a]);
  act(() => useCompose.getState().update(a, { minimized: false }));
  act(() => { void go("/mail/inbox?t=1&c=x", { replace: true }); });
  expect(down()).toEqual([]);
  act(() => { void go("/mail/inbox?t=1"); });
  expect(down()).toEqual([a]);
});
