import { describe, expect, it } from "vitest";
import { db, hz, num } from "../src/lib/format";

describe("format", () => {
  it("prints server dB values with a real minus sign and silence as minus infinity", () => {
    expect(db(-6.24)).toBe("−6.2 dB");
    expect(db(3)).toBe("+3.0 dB");
    expect(db(0)).toBe("0.0 dB");
    expect(db(-0.01)).toBe("0.0 dB");
    expect(db(null)).toBe("−∞ dB");
  });
  it("prints frequencies", () => {
    expect(hz(80)).toBe("80 Hz");
    expect(hz(1000)).toBe("1 kHz");
    expect(hz(2500)).toBe("2.5 kHz");
    expect(hz(12000)).toBe("12 kHz");
  });
  it("prints units", () => {
    expect(num(-45, "dB")).toBe("−45 dB");
    expect(num(60, "%")).toBe("60%");
    expect(num(4.2, ":1", 1)).toBe("4.2:1");
  });
});
