import { beforeEach, describe, expect, it } from "vitest";
import {
  chainView, commitChain, fetchedChains, lastRemoval, rememberRemoval, resetChainState, rollbacks, undoRemoval, useChainApi,
  type ChainApi, type ChainResult,
} from "../src/lib/chainstore";
import { moveStage, removeStage, type Chain, type ChainPut } from "../src/lib/chains";
import { notices } from "../src/lib/notices";

// each test edits its own channel, so a request left in flight by one test cannot hold up the next
let CH = "mic";
let n = 0;
const chain = (): Chain => ({
  channelId: CH as Chain["channelId"],
  enabled: true,
  maxStages: 16,
  latencyMs: 11.5,
  stages: [
    { id: "g", type: "gain", enabled: true, params: {}, latencyMs: 0 },
    { id: "d", type: "denoiser", enabled: true, params: {}, latencyMs: 10 },
    { id: "l", type: "limiter", enabled: true, params: { ceilingDb: -1 }, latencyMs: 1.5 },
  ],
});

/** A server double: answers each PUT when told to, with success or a problem. */
function fakeServer() {
  const puts: ChainPut[] = [];
  let answer: (r: ChainResult<Chain>) => void = () => {};
  const api: ChainApi = {
    catalog: async () => ({ ok: true, data: [] }),
    get: async () => ({ ok: true, data: chain() }),
    put: (_ch, body) => {
      puts.push(body);
      return new Promise((r) => (answer = r));
    },
    patch: async () => ({ ok: false, status: 500, problem: null }),
  };
  return { api, puts, reply: (r: ChainResult<Chain>) => answer(r) };
}

const order = () => chainView(CH)!.stages.map((s) => s.id);
const tick = () => new Promise((r) => setTimeout(r, 0));

describe("optimistic chain edits", () => {
  let srv: ReturnType<typeof fakeServer>;
  beforeEach(() => {
    CH = `ch${++n}`;
    resetChainState();
    srv = fakeServer();
    useChainApi(srv.api);
    fetchedChains.value = { [CH]: chain() };
    notices.value = [];
    lastRemoval.value = null;
  });

  it("shows a reorder at once, sends the whole chain, and takes the server's answer", async () => {
    const v = chainView(CH)!;
    const done = commitChain(CH, true, moveStage(v.stages, 2, 0), "Move Limiter");
    expect(order()).toEqual(["l", "g", "d"]);
    expect(chainView(CH)!.pending).toBe(true);
    await tick();
    expect(srv.puts[0]!.stages.map((s) => s.id)).toEqual(["l", "g", "d"]);
    const ok = { ...chain(), stages: moveStage(chain().stages, 2, 0) };
    srv.reply({ ok: true, data: ok });
    expect(await done).toBe(true);
    expect(chainView(CH)!.pending).toBe(false);
    expect(order()).toEqual(["l", "g", "d"]);
  });

  it("rolls back and explains on a 409, like a failed cable drag", async () => {
    const before = rollbacks.value;
    const done = commitChain(CH, true, moveStage(chainView(CH)!.stages, 0, 2), "Move Gain");
    expect(order()).toEqual(["d", "l", "g"]);
    await tick();
    srv.reply({ ok: false, status: 409, problem: { title: "stage_not_allowed", detail: "Not here." } });
    expect(await done).toBe(false);
    expect(order()).toEqual(["g", "d", "l"]);
    expect(rollbacks.value).toBe(before + 1);
    const n = notices.value.at(-1)!;
    expect(n.tone).toBe("error");
    expect(n.title).toBe("Move Gain failed");
    expect(n.body).toMatch(/Not here\..*back as it was/);
  });

  it("says the mixer is unreachable when the request never arrives", async () => {
    const done = commitChain(CH, true, chainView(CH)!.stages.slice(1), "Remove Gain");
    await tick();
    srv.reply({ ok: false, status: 0, problem: undefined });
    await done;
    expect(notices.value.at(-1)!.body).toMatch(/not reachable/);
    expect(order()).toEqual(["g", "d", "l"]);
  });

  it("coalesces edits made while one is in flight: only the latest chain is sent next", async () => {
    const s = chainView(CH)!.stages;
    void commitChain(CH, true, moveStage(s, 0, 1), "Move");
    await tick();
    void commitChain(CH, true, moveStage(s, 0, 2), "Move");
    void commitChain(CH, true, moveStage(s, 2, 0), "Move");
    expect(order()).toEqual(["l", "g", "d"]);
    srv.reply({ ok: true, data: { ...chain(), stages: moveStage(chain().stages, 0, 1) } });
    await tick();
    await tick();
    expect(srv.puts).toHaveLength(2);
    expect(srv.puts[1]!.stages.map((x) => x.id)).toEqual(["l", "g", "d"]);
  });

  it("undoes a removal: the stage goes back in place with its settings", async () => {
    const { stages, removed } = removeStage(chainView(CH)!.stages, "l");
    void commitChain(CH, true, stages, "Remove Limiter");
    await tick();
    srv.reply({ ok: true, data: { ...chain(), stages } });
    await tick();
    rememberRemoval(CH, removed!, 0);
    undoRemoval();
    const v = chainView(CH)!;
    expect(v.stages.map((s) => s.type)).toEqual(["gain", "denoiser", "limiter"]);
    expect(v.stages[2]!.params).toEqual({ ceilingDb: -1 });
    expect(lastRemoval.value).toBeNull();
    await tick();
    // the PUT for the restored stage has no id: the server assigns a new one
    expect(srv.puts.at(-1)!.stages[2]).not.toHaveProperty("id");
  });
});
