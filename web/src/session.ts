import { createContext, useContext, useMemo } from "react";
import type { Me } from "./api/types";
import type { UserFormat } from "./format";
import { pickerFormats, type PickerFormats } from "./picker";

export const MeContext = createContext<Me | null>(null);

export function useMe(): Me {
  const me = useContext(MeContext);
  if (!me) throw new Error("useMe outside of an authenticated tree");
  return me;
}

export function useUserFormat(): UserFormat {
  const me = useMe();
  return { locale: me.locale, timeZone: me.timeZone, hourCycle: me.hourCycle };
}

/** How date fields show dates and read what is typed. */
export function usePickerFormats(): PickerFormats {
  const { locale, hourCycle } = useMe();
  return useMemo(() => pickerFormats({ locale, hourCycle }), [locale, hourCycle]);
}

export function useCan(permission: string): boolean {
  return useMe().permissions.includes(permission);
}
