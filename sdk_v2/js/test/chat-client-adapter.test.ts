import { afterEach, describe, expect, it, vi } from "vitest";

import { Item } from "../src/items.js";
import type { Model } from "../src/model.js";
import { ChatClient } from "../src/openai/chatClient.js";
import type { Response } from "../src/response.js";
import type { ChatSession } from "../src/session.js";

const { processRequest, processStreamingRequest, dispose } = vi.hoisted(() => ({
  processRequest: vi.fn<ChatSession["processRequest"]>(),
  processStreamingRequest: vi.fn<ChatSession["processStreamingRequest"]>(),
  dispose: vi.fn(),
}));

vi.mock("../src/request.js", () => ({
  Request: class {
    addItem(): this {
      return this;
    }
  },
}));

vi.mock("../src/session.js", () => ({
  ChatSession: class {
    processRequest = processRequest;
    processStreamingRequest = processStreamingRequest;
    dispose = dispose;
  },
}));

describe("ChatClient cancellation adapter", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    vi.resetAllMocks();
  });

  it.each([false, true])(
    "preserves the session outcome after abort and permits a subsequent call (cancelled=%s)",
    async (cancelled) => {
      const client = new ChatClient({ id: "adapter-test-model" } as Model);
      const controller = new AbortController();
      let resolve!: (response: Response) => void;
      let reject!: (error: Error) => void;
      processRequest.mockReturnValueOnce(
        new Promise<Response>((resolveResponse, rejectResponse) => {
          resolve = resolveResponse;
          reject = rejectResponse;
        }),
      );
      const completion = { choices: [{ message: { role: "assistant", content: "Hello." } }] };
      const response: Response = {
        output: [Item.text(JSON.stringify(completion), "openai-json")],
        finishReason: "stop",
        usage: { promptTokens: 1, completionTokens: 1, totalTokens: 2 },
      };
      const abortError = Object.assign(new Error("Request cancelled"), { name: "AbortError" });
      const pending = client.completeChat([{ role: "user", content: "Say hello." }], undefined, {
        signal: controller.signal,
      });
      const outcome = cancelled
        ? expect(pending).rejects.toBe(abortError)
        : expect(pending).resolves.toEqual(completion);
      expect(processRequest).toHaveBeenCalledWith(expect.anything(), { signal: controller.signal });
      expect(dispose).not.toHaveBeenCalled();

      controller.abort();
      if (cancelled) reject(abortError);
      else resolve(response);
      await outcome;
      expect(dispose).toHaveBeenCalledTimes(1);

      processRequest.mockResolvedValueOnce(response);
      await expect(client.completeChat([{ role: "user", content: "Say hello again." }])).resolves.toEqual(completion);
      expect(dispose).toHaveBeenCalledTimes(2);
    },
  );

  it("drops malformed calls from completed responses but preserves valid custom calls", async () => {
    const warning = vi.spyOn(console, "warn").mockImplementation(() => {});
    const completion = {
      object: "chat.completion",
      choices: [
        {
          finish_reason: "tool_calls",
          message: {
            tool_calls: [
              { id: "a", type: "function", function: { name: "get_weather", arguments: "{}" } },
              { id: "b", type: "function", function: { arguments: "null" } },
              { id: "c", type: "custom", custom: { name: "lookup", input: "city" } },
            ],
          },
        },
        {
          finish_reason: "tool_calls",
          message: {
            tool_calls: [{ id: "d", type: "function", function: { arguments: "null" } }],
          },
        },
      ],
    };
    const response: Response = {
      output: [Item.text(JSON.stringify(completion), "openai-json")],
      finishReason: "stop",
      usage: { promptTokens: 1, completionTokens: 1, totalTokens: 2 },
    };
    processRequest.mockResolvedValueOnce(response);

    const client = new ChatClient({ id: "adapter-test-model" } as Model);
    const result = await client.completeChat([{ role: "user", content: "Call a tool." }]);

    expect(result.choices[0].message.tool_calls).toEqual([
      { id: "a", type: "function", function: { name: "get_weather", arguments: "{}" } },
      { id: "c", type: "custom", custom: { name: "lookup", input: "city" } },
    ]);
    expect(result.choices[1].message).not.toHaveProperty("tool_calls");
    expect(result.choices[1].finish_reason).toBe("tool_calls");
    expect(warning).toHaveBeenCalledTimes(2);
    expect(warning).toHaveBeenCalledWith("Dropping malformed tool call from Foundry Local response");
  });

  it("preserves partial tool-call fragments in streamed chunks", async () => {
    const chunk = {
      object: "chat.completion.chunk",
      choices: [
        {
          index: 0,
          finish_reason: null,
          delta: {
            tool_calls: [{ index: 0, type: "function", function: { arguments: "{" } }],
          },
        },
      ],
    };
    const streamingResponse = {
      response: Promise.resolve({
        output: [],
        finishReason: "stop",
        usage: { promptTokens: 1, completionTokens: 1, totalTokens: 2 },
      }),
      async *[Symbol.asyncIterator]() {
        yield Item.text(JSON.stringify(chunk), "openai-json");
      },
    };
    processStreamingRequest.mockReturnValueOnce(streamingResponse);

    const client = new ChatClient({ id: "adapter-test-model" } as Model);
    const result: unknown[] = [];
    for await (const item of client.completeStreamingChat([{ role: "user", content: "Call a tool." }])) {
      result.push(item);
    }

    expect(result).toEqual([chunk]);
  });
});
