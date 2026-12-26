import { useEffect } from "react";
import type { Paged } from "../../api/types";

/**
 * Goes back when the page shown is past the end: after the last row of page 2 was released or removed, the list was empty while its
 * pager stood on page 1, and pressing "1" did nothing.
 */
export function usePageInRange(data: Paged<unknown> | undefined, page: number, pageSize: number, show: (page: number) => void) {
  const last = data ? Math.max(1, Math.ceil(data.total / pageSize)) : page;
  useEffect(() => {
    if (page > last) show(last);
  }, [page, last]); // eslint-disable-line react-hooks/exhaustive-deps
}
