import { useEffect } from "react";
import { ComposeWindow } from "./ComposeWindow";
import { useCompose } from "./composeStore";
import { usePaneCompose } from "./readingPane";
import { askBeforeLeaving } from "./unsaved";

/** Compose windows: in the reading pane where there is one (Outlook), else at the bottom end of the screen, side by side (PROMPT 6.4). */
export function ComposeDock() {
  const windows = useCompose((s) => s.windows);
  useEffect(() => {
    window.addEventListener("beforeunload", askBeforeLeaving);
    return () => window.removeEventListener("beforeunload", askBeforeLeaving);
  }, []);
  const pane = usePaneCompose(windows);
  // Room for the ones put down, under the message in the pane.
  const down = pane.key && windows.some((w) => w.key !== pane.key) ? 48 : 0;
  if (windows.length === 0) return null;
  return (
    <div className="bm-compose-dock">
      {windows.map((w) => (
        <ComposeWindow key={w.key} w={w} hasPane={pane.box !== null}
          pane={pane.box && w.key === pane.key ? { ...pane.box, height: pane.box.height - down } : null} />
      ))}
    </div>
  );
}
