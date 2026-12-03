import { describe, expect, it } from "vitest";
import { parseSseBlock } from "./sse";

describe("parseSseBlock", () => {
  it("reads id, event, and data and skips comments", () => {
    const frame = parseSseBlock("id: 17\nevent: text_delta\n: ping\ndata: {\"content\":\"hi\"}");
    expect(frame).toEqual({ id: 17, event: "text_delta", data: "{\"content\":\"hi\"}" });
  });

  it("returns null for a comment-only block", () => {
    expect(parseSseBlock(": ping")).toBeNull();
  });
});
