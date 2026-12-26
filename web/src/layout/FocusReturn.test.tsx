import { useState } from "react";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { Button, Modal } from "antd";
import { expect, it } from "vitest";
import { FocusReturn } from "./FocusReturn";
import "../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

function Page() {
  const [open, setOpen] = useState(0);
  return (
    <>
      <FocusReturn />
      <Button onClick={() => setOpen(1)}>{"first"}</Button>
      {open > 0 && <Modal open footer={null}><Button onClick={() => setOpen(2)}>{"second"}</Button><Button onClick={() => setOpen(0)}>{"save"}</Button></Modal>}
      {open > 1 && <Modal open footer={null}><Button onClick={() => setOpen(1)}>{"inner save"}</Button></Modal>}
    </>
  );
}

it("a dialog that is done gives the focus back to what opened it, one dialog at a time", async () => {
  render(<Page />);
  const press = async (name: string) => { const b = await screen.findByRole("button", { name, hidden: true }); b.focus(); fireEvent.click(b); return b; };
  const first = await press("first");
  const second = await press("second");
  await press("inner save");
  await waitFor(() => expect(document.activeElement).toBe(second));
  await press("save");
  await waitFor(() => expect(document.activeElement).toBe(first));
}, 30_000);

function Long() {
  const [open, setOpen] = useState(false);
  return (
    <>
      <FocusReturn />
      <Button onClick={() => setOpen(true)}>{"write"}</Button>
      {open && <div className="bm-compose">{Array.from({ length: 40 }, (_, i) => <button key={i} onClick={() => setOpen(false)}>{`tool ${i}`}</button>)}</div>}
    </>
  );
}

it("also after the Tab key went through a whole new mail with all its tools", async () => {
  render(<Long />);
  const write = screen.getByRole("button", { name: "write" });
  write.focus();
  fireEvent.click(write);
  const tools = screen.getAllByRole("button", { name: /^tool/ });
  for (const b of tools) b.focus();
  fireEvent.click(tools.at(-1)!);
  await waitFor(() => expect(document.activeElement).toBe(write));
});
