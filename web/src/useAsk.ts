import { useCallback } from "react";
import { App } from "antd";

/** Asks before something that cannot be taken back; true when the person says yes (BUG-646). */
export function useAsk(): (title: string, body: string, ok: string) => Promise<boolean> {
  const { modal } = App.useApp();
  return useCallback((title, body, ok) => new Promise<boolean>((resolve) => {
    modal.confirm({ title, content: body, okText: ok, okButtonProps: { danger: true }, onOk: () => resolve(true), onCancel: () => resolve(false) });
  }), [modal]);
}
