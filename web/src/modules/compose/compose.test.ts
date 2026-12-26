import { describe, expect, it } from "vitest";
import { addMentioned, asGuid, mailtoAppUrl, mentionQuery, isValidAddress, parseMailto, parseRecipients, textToHtml, scheduleSuggestions, sendWarnings, toEditorHtml, stillMatches, toStoredHtml, picturesIn, quotedPicture, sentAsFiles, zonedToUtc } from "./compose";

describe("addresses", () => {
  it("accepts international addresses (RFC 6531) and rejects broken ones", () => {
    expect(isValidAddress("lan@bluemail.test")).toBe(true);
    expect(isValidAddress("người.gửi@ví-dụ.vn")).toBe(true);
    expect(isValidAddress("用户@例子.广告")).toBe(true);
    expect(isValidAddress("a@b")).toBe(false);
    expect(isValidAddress("a b@x.test")).toBe(false);
    expect(isValidAddress("a..b@x.test")).toBe(false);
    expect(isValidAddress("@x.test")).toBe(false);
    expect(isValidAddress("a@-x.test")).toBe(false);
  });

  it("splits pasted lists, keeping quoted commas", () => {
    const r = parseRecipients('"Lê, Minh" <minh@x.test>; lan@x.test\nTrần An <an@x.test>, broken@, ');
    expect(r.valid).toEqual([
      { name: "Lê, Minh", address: "minh@x.test" },
      { name: null, address: "lan@x.test" },
      { name: "Trần An", address: "an@x.test" },
    ]);
    expect(r.invalid).toEqual(["broken@"]);
  });
});

describe("send warnings", () => {
  const base = { subject: "Hi", html: "<p>x</p>", attachments: 0, recipients: [{ name: null, address: "a@bluemail.test" }], ourDomains: ["bluemail.test"], mode: "new" };
  it("warns about an empty subject and a promised attachment, not about the quote", () => {
    expect(sendWarnings({ ...base, subject: " " })).toEqual(["noSubject"]);
    expect(sendWarnings({ ...base, html: "<p>Em gửi kèm báo giá</p>" })).toEqual(["missingAttachment"]);
    expect(sendWarnings({ ...base, html: "<p>Đã nhận</p><blockquote>see attached file</blockquote>" })).toEqual([]);
    expect(sendWarnings({ ...base, html: "<p>see attached</p>", attachments: 1 })).toEqual([]);
  });
  it("warns about large external sends and long reply-all", () => {
    const many = Array.from({ length: 30 }, (_, i) => ({ name: null, address: `p${i}@other.test` }));
    expect(sendWarnings({ ...base, recipients: many })).toContain("manyExternal");
    expect(sendWarnings({ ...base, recipients: many, mode: "replyAll" })).toContain("longReplyAll");
  });
});

describe("scheduling", () => {
  it("converts wall-clock time in a zone to UTC, across DST", () => {
    expect(zonedToUtc(2026, 11, 24, 8, 0, "Asia/Ho_Chi_Minh").toISOString()).toBe("2026-11-24T01:00:00.000Z");
    expect(zonedToUtc(2026, 7, 1, 8, 0, "Europe/London").toISOString()).toBe("2026-07-01T07:00:00.000Z");
    expect(zonedToUtc(2026, 12, 1, 8, 0, "Europe/London").toISOString()).toBe("2026-12-01T08:00:00.000Z");
  });
  it("suggests this afternoon only in the morning, tomorrow 8:00 and next Monday 8:00", () => {
    // Monday 2026-11-23 09:30 in Hanoi
    const morning = scheduleSuggestions(new Date("2026-11-23T02:30:00Z"), "Asia/Ho_Chi_Minh");
    expect(morning.map((s) => [s.key, s.at.toISOString()])).toEqual([
      ["thisAfternoon", "2026-11-23T06:00:00.000Z"],
      ["tomorrowMorning", "2026-11-24T01:00:00.000Z"],
      ["mondayMorning", "2026-11-30T01:00:00.000Z"],
    ]);
    const evening = scheduleSuggestions(new Date("2026-11-23T13:00:00Z"), "Asia/Ho_Chi_Minh");
    expect(evening.map((s) => s.key)).toEqual(["tomorrowMorning", "mondayMorning"]);
    // On a Sunday tomorrow is Monday: one entry, not the same time twice.
    const sunday = scheduleSuggestions(new Date("2026-11-22T13:00:00Z"), "Asia/Ho_Chi_Minh");
    expect(sunday.map((s) => [s.key, s.at.toISOString()])).toEqual([["tomorrowMorning", "2026-11-23T01:00:00.000Z"]]);
  });
});

describe("inline images", () => {
  const id = "0123456789abcdef0123456789abcdef";
  it("round-trips between editor blob URLs and cid references", () => {
    const stored = toStoredHtml(`<p>x</p><img src="blob:http://x/1" data-upload="${id}">`);
    expect(stored).toContain(`src="cid:${id}@upload"`);
    expect(picturesIn(stored)).toEqual([id]);
    expect(toEditorHtml(stored, () => "blob:http://x/2")).toContain('src="blob:http://x/2"');
  });
});

describe("pictures of a quoted message (BUG-668)", () => {
  const ref = "0123456789abcdef0123456789abcdef.1.2@part";
  it("round-trip like uploads", () => {
    const html = `<p><img src="cid:${ref}"></p>`;
    expect(picturesIn(html)).toEqual([ref]);
    expect(quotedPicture(ref)).toEqual({ messageId: "01234567-89ab-cdef-0123-456789abcdef", part: "1.2" });
    const shown = toEditorHtml(html, () => "blob:http://x/3");
    expect(shown).toContain('src="blob:http://x/3"');
    expect(toStoredHtml(shown)).toContain(`src="cid:${ref}"`);
    expect(toStoredHtml(toEditorHtml(html, () => undefined))).toContain(`src="cid:${ref}"`);
    expect(quotedPicture("0123456789abcdef0123456789abcdef")).toBeNull();
  });

  it("are listed as files only in plain text, while the text still has them (BUG-667)", () => {
    const file = (kind: "upload" | "part", inline: boolean, partPath: string | null = null) => ({
      kind, uploadId: kind === "upload" ? "01234567-89ab-cdef-0123-456789abcdef" : null, messageId: kind === "part" ? "01234567-89ab-cdef-0123-456789abcdef" : null,
      partPath, fileName: "x", contentType: "image/png", size: 1, inline,
    });
    const attachments = [file("upload", false), file("part", true, "1.2"), file("part", true, "1.3")];
    expect(sentAsFiles({ attachments, html: `<img data-upload="${ref}">`, plainText: false })).toEqual([attachments[0]]);
    expect(sentAsFiles({ attachments, html: `<img data-upload="${ref}">`, plainText: true })).toEqual([attachments[0], attachments[1]]);
  });
});

describe("upload ids", () => {
  it("are sent to the API as hyphenated Guids", () => {
    expect(asGuid("34f9852705564b2eb290db88a71c499b")).toBe("34f98527-0556-4b2e-b290-db88a71c499b");
    expect(asGuid("34F98527-0556-4B2E-B290-DB88A71C499B")).toBe("34f98527-0556-4b2e-b290-db88a71c499b");
    expect(asGuid("not-an-id")).toBe("not-an-id");
  });
});

describe("@mentions", () => {
  it("finds the name typed after @, not an e-mail address", () => {
    expect(mentionQuery("Chào @Ho")).toBe("Ho");
    expect(mentionQuery("@Nguyễn")).toBe("Nguyễn");
    expect(mentionQuery("(@an")).toBe("an");
    expect(mentionQuery("gửi an@doitac")).toBeNull();
    expect(mentionQuery("Chào @Hoa ")).toBeNull();
    expect(mentionQuery("Chào @")).toBeNull();
  });

  it("adds the person to To once", () => {
    const hoa = { name: "Hoa", address: "hoa@bluemail.test" };
    expect(addMentioned([], [], hoa)).toEqual([hoa]);
    expect(addMentioned([{ name: null, address: "HOA@bluemail.test" }], [], hoa)).toHaveLength(1);
    expect(addMentioned([], [hoa], hoa)).toEqual([]);
  });
});

describe("recipient suggestions", () => {
  it("drop the ones that no longer match what is typed (BUG-097)", () => {
    const minh = { name: "Nguyễn Đức Minh", address: "minh@bluemail.test" };
    expect(stillMatches(minh, "minh@blue")).toBe(true);
    expect(stillMatches(minh, "đức")).toBe(true);
    expect(stillMatches(minh, "duc")).toBe(true); // typed without accents (BUG-751)
    expect(stillMatches(minh, "nguon@doitac.test")).toBe(false);
    expect(stillMatches(minh, " ")).toBe(false);
  });
});

describe("mailto links (RFC 6068)", () => {
  it("keeps every recipient of every field, subject and body", () => {
    const r = parseMailto("mailto:an@example.com,binh@example.com?cc=chi%40example.com&bcc=dung@example.com,an@example.com&subject=H%E1%BB%8Dp%20tu%E1%BA%A7n&body=D%C3%B2ng%201%0D%0AD%C3%B2ng%202&from=evil@example.com")!;
    expect(r.to.map((x) => x.address)).toEqual(["an@example.com", "binh@example.com"]);
    expect(r.cc.map((x) => x.address)).toEqual(["chi@example.com"]);
    expect(r.bcc.map((x) => x.address)).toEqual(["dung@example.com", "an@example.com"]);
    expect(r.subject).toBe("Họp tuần");
    expect(r.body).toBe("Dòng 1\nDòng 2");
  });

  it("takes to= in the query, ignores bad addresses and refuses what is not a mailto", () => {
    expect(parseMailto("mailto:?to=an@example.com&to=not-an-address")!.to.map((x) => x.address)).toEqual(["an@example.com"]);
    expect(parseMailto("mailto:?subject=only")!.subject).toBe("only");
    expect(parseMailto("mailto:")).toBeNull();
    expect(parseMailto("https://example.com")).toBeNull();
    expect(parseMailto("mailto:an@example.com?subject=%E0%A4%A")!.subject).toBe("%E0%A4%A");
  });

  it("escapes the body and points links at this app", () => {
    expect(textToHtml("a<b>\nc & d")).toBe("<p>a&lt;b&gt;</p><p>c &amp; d</p>");
    expect(mailtoAppUrl("https://mail.bluemail.test", "mailto:an@example.com?subject=x y")).toBe(
      "https://mail.bluemail.test/mail/inbox?mailto=mailto%3Aan%40example.com%3Fsubject%3Dx%20y");
  });
});
