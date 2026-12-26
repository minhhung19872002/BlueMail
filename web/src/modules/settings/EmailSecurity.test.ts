import { describe, expect, it } from "vitest";
import { commonName } from "./EmailSecurity";

describe("commonName", () => {
  it("reads names with commas and quotes, as .NET writes them (BUG-766)", () => {
    expect(commonName("CN=An Nguyen, O=Blue, C=VN")).toBe("An Nguyen");
    expect(commonName('C=VN, O=Blue, CN="Blue Star Co., Ltd. CA"')).toBe("Blue Star Co., Ltd. CA");
    expect(commonName('CN="An ""Andy"" Nguyen, Sales", O=Blue')).toBe('An "Andy" Nguyen, Sales');
    expect(commonName("O=Blue")).toBe("O=Blue");
  });
});
