import { useEffect, useRef, useState } from "react";
import { Select } from "antd";
import { composeApi, type Suggestion } from "../compose/composeApi";
import { isValidAddress, stillMatches } from "../compose/compose";

interface Props {
  /** Given by the form item around it. */
  id?: string;
  value?: string[];
  onChange?: (v: string[]) => void;
  label: string;
  placeholder?: string;
}

/** Addresses of people for an event: typed, pasted as a list, or chosen from the same suggestions as in a new mail. */
export function GuestSelect({ id, value = [], onChange, label, placeholder }: Props) {
  const [text, setText] = useState("");
  const [found, setFound] = useState<Suggestion[]>([]);
  const timer = useRef<number | undefined>(undefined);
  // The text the latest request was for: an answer for anything else is stale.
  const asked = useRef<string | null>(null);
  useEffect(() => () => window.clearTimeout(timer.current), []);

  const search = (q: string) => {
    setText(q);
    setFound((now) => now.filter((s) => stillMatches(s, q)));
    window.clearTimeout(timer.current);
    asked.current = null;
    if (q.trim().length < 2) {
      setFound([]);
      return;
    }
    timer.current = window.setTimeout(() => {
      asked.current = q;
      void composeApi.suggest(q).then((s) => { if (asked.current === q) setFound(s); }, () => undefined);
    }, 200);
  };
  const change = (v: string[]) => {
    onChange?.(v);
    search("");
  };

  const chosen = new Set(value.map((a) => a.trim().toLowerCase()));
  const options = found.filter((s) => !chosen.has(s.address.toLowerCase())).map((s) => ({
    value: s.address,
    // antd puts the typed text before the choices unless one of them equals it here: Enter takes the first person, or the whole address typed.
    typed: isValidAddress(text.trim()) ? s.address : text,
    label: <span className="bm-suggest"><span className="bm-strong">{s.name || s.address}</span> {s.name && <span className="bm-muted">{s.address}</span>}</span>,
  }));
  return (
    <Select id={id} mode="tags" className="bm-full" tokenSeparators={[",", ";", " "]} open={options.length > 0} suffixIcon={null} filterOption={false}
      optionFilterProp="typed" optionLabelProp="value" searchValue={text} onSearch={search} onBlur={() => search("")}
      value={value} onChange={change} options={options} aria-label={label} placeholder={placeholder} />
  );
}
