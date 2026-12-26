import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { Form, Input } from "antd";
import { useOnce } from "./useOnce";
import "./testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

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

  it("a form with an empty field ends the work without an error of the page", async () => {
    const saved = vi.fn();
    const ended = vi.fn();
    function Dialog() {
      const [form] = Form.useForm();
      const [, once] = useOnce();
      return (
        <Form form={form}>
          <Form.Item name="name" rules={[{ required: true, message: "missing" }]}><Input /></Form.Item>
          <button type="button" onClick={() => void once(() => form.validateFields().then(saved)).then(() => ended("quietly"), () => ended("with an error"))}>{"x"}</button>
        </Form>
      );
    }
    render(<Dialog />);
    fireEvent.click(screen.getByText("x"));
    await screen.findByText("missing");
    await waitFor(() => expect(ended).toHaveBeenCalledWith("quietly"));
    expect(saved).not.toHaveBeenCalled();
  }, 30_000);
});
