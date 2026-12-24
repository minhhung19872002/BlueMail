import { useEffect } from "react";
import { ComposeWindow } from "./ComposeWindow";
import { useCompose } from "./composeStore";
import { askBeforeLeaving } from "./unsaved";

/** Compose windows float at the bottom end of the screen, side by side (PROMPT 6.4). */
export function ComposeDock() {
  const windows = useCompose((s) => s.windows);
  useEffect(() => {
    window.addEventListener("beforeunload", askBeforeLeaving);
    return () => window.removeEventListener("beforeunload", askBeforeLeaving);
  }, []);
  if (windows.length === 0) return null;
  return (
    <div className="bm-compose-dock">
      {windows.map((w) => <ComposeWindow key={w.key} w={w} />)}
    </div>
  );
}
