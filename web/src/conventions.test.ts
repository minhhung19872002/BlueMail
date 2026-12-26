import { readdirSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import en from "./i18n/locales/en.json";
import vi from "./i18n/locales/vi.json";

const root = join(__dirname);
const locales: Record<string, unknown> = { en, vi };

function files(dir: string, ext: RegExp): string[] {
  return readdirSync(dir).flatMap((name) => {
    const p = join(dir, name);
    return statSync(p).isDirectory() ? files(p, ext) : ext.test(name) ? [p] : [];
  });
}

function flatten(obj: unknown, prefix = ""): Record<string, string> {
  const out: Record<string, string> = {};
  for (const [k, v] of Object.entries(obj as Record<string, unknown>)) {
    const key = prefix ? `${prefix}.${k}` : k;
    if (typeof v === "string") out[key] = v;
    else Object.assign(out, flatten(v, key));
  }
  return out;
}

const sources = files(root, /\.(ts|tsx)$/).filter((f) => !f.endsWith(".test.ts") && !f.endsWith(".test.tsx"));

describe("translations", () => {
  const enKeys = Object.keys(flatten(en)).sort();

  it("every language has exactly the keys of English", () => {
    for (const [lang, table] of Object.entries(locales)) {
      expect(Object.keys(flatten(table)).sort(), lang).toEqual(enKeys);
    }
  });

  it("every literal t('...') key used in code exists", () => {
    const used = new Set<string>();
    for (const f of sources) {
      for (const m of readFileSync(f, "utf8").matchAll(/\bt\(\s*"([a-zA-Z0-9_.]+)"/g)) used.add(m[1]!);
    }
    const missing = [...used].filter((k) => !enKeys.includes(k));
    expect(missing).toEqual([]);
  });

  it("interpolation variables match across languages", () => {
    // ICU arguments are "{name}" or "{name, type...}"; plural branches like "{Inbox (#)}" are not arguments.
    const vars = (s: string) => [...s.matchAll(/\{(\w+)\s*[,}]/g)].map((m) => m[1]).sort();
    const enFlat = flatten(en);
    for (const [lang, table] of Object.entries(locales)) {
      for (const [k, v] of Object.entries(flatten(table))) {
        expect(new Set(vars(v)), `${lang}:${k}`).toEqual(new Set(vars(enFlat[k]!)));
      }
    }
  });

  it("a text gets every value it names where it is shown", () => {
    // t("key", { a, b: … }): a value left out makes the whole text come out raw, braces and all.
    const names = (s: string) => new Set([...s.matchAll(/\{(\w+)\s*[,}]/g)].map((m) => m[1]!));
    const texts = flatten(en);
    const missing: string[] = [];
    for (const f of sources) {
      const s = readFileSync(f, "utf8");
      for (const m of s.matchAll(/\bt\(\s*"([a-zA-Z0-9_.]+)"\s*(,\s*\{)?/g)) {
        const wanted = names(texts[m[1]!] ?? "");
        if (wanted.size === 0 || (!m[2] && s[m.index + m[0].length] !== ")")) continue; // given as a variable
        let i = m.index + m[0].length;
        let given = "";
        for (let depth = 1; m[2] && depth > 0; i++) {
          depth += "{([".includes(s[i]!) ? 1 : "})]".includes(s[i]!) ? -1 : 0;
          if (depth === 1) given += s[i];
        }
        if (given.includes("...")) continue;
        for (const w of wanted) if (!new RegExp(`(^|,)\\s*${w}\\s*(:|,|$)`).test(given)) missing.push(`${f}: ${m[1]} {${w}}`);
      }
    }
    expect(missing).toEqual([]);
  });
});

describe("source conventions", () => {
  const tsx = sources.filter((f) => f.endsWith(".tsx"));

  it("no colour literals in TSX (colours come from theme tokens)", () => {
    const offenders = tsx.filter((f) => /#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\(/.test(readFileSync(f, "utf8")));
    expect(offenders).toEqual([]);
  });

  it("no `any` type", () => {
    const offenders = sources.filter((f) => /:\s*any\b|<any>|as any\b/.test(readFileSync(f, "utf8")));
    expect(offenders).toEqual([]);
  });

  it("no hard-coded text between JSX tags", () => {
    const offenders: string[] = [];
    for (const f of tsx) {
      // Text after a real tag end (not "=>" / "->"), without code characters, before the next tag.
      for (const m of readFileSync(f, "utf8").matchAll(/(?<![=-])>\s*([^<>{}\n()"'=&?;:]*\p{L}{2,}[^<>{}\n()"'=&?;:]*)\s*</gu)) {
        offenders.push(`${f}: ${m[1]!.trim()}`);
      }
    }
    expect(offenders).toEqual([]);
  });

  it("no physical left/right in styles (RTL-safe logical properties)", () => {
    const css = files(root, /\.css$/).map((f) => readFileSync(f, "utf8")).join("\n");
    const code = sources.map((f) => readFileSync(f, "utf8")).join("\n");
    expect(css + code).not.toMatch(/\b(margin|padding)-(left|right)\b|\b(marginLeft|marginRight|paddingLeft|paddingRight)\b|text-align:\s*(left|right)/);
  });

  it("HTTP only through src/api", () => {
    const offenders = sources.filter((f) => !f.includes(join("src", "api")) && !f.endsWith("config.ts") && /\bfetch\(/.test(readFileSync(f, "utf8")));
    expect(offenders).toEqual([]);
  });
});

describe("dialogs", () => {
  it("that save something cannot be confirmed twice: confirmLoading while it runs, see useOnce (BUG-638)", () => {
    const open: string[] = [];
    for (const f of sources) {
      const s = readFileSync(f, "utf8");
      for (const m of s.matchAll(/<(Modal|Drawer)\b/g)) {
        let depth = 0;
        let i = m.index + m[0].length;
        for (; i < s.length && !(s[i] === ">" && depth === 0); i++) depth += s[i] === "{" ? 1 : s[i] === "}" ? -1 : 0;
        const tag = s.slice(m.index, i);
        // Work that goes to the server: void …, an async function, or a function of its own.
        const ok = /onOk=\{([\s\S]*)/.exec(tag)?.[1] ?? "";
        if (/^\(\) => void |^async |^\w+\}/.test(ok) && !/oading/.test(tag)) open.push(`${f}: ${ok.slice(0, 60)}`);
      }
    }
    expect(open).toEqual([]);
  });
});

describe("toasts", () => {
  it("are never returned: the promise ends when the toast closes, and buttons and dialogs waited for that (BUG-624)", () => {
    const returned = sources.filter((f) => /=>\s*message\.(success|error|info|warning|loading|open)\(/.test(readFileSync(f, "utf8")));
    expect(returned).toEqual([]);
  });
});
