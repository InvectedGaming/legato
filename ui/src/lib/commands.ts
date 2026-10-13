// Every command the UI sends. Thin, typed wrappers over the /api/v1 endpoints; the server validates and answers
// with the updated resource, and the matching event updates `mixer`.
import type { ChannelId, EqUpdate, MicProcessingUpdate, components } from "@client";
import { api, run, sendLatest } from "./api";

type S = components["schemas"];
type Mix = "main" | "monitoring" | "streaming";
type MixId = "monitoring" | "streaming";
const ch = (channelId: ChannelId) => ({ params: { path: { channelId } } });

export const setChannelFader = (id: ChannelId, mix: Mix, volume: number) =>
  sendLatest(`ch/${id}/${mix}`, volume, (v) =>
    run(`Set ${id} ${mix}`, () => api.PATCH("/api/v1/channels/{channelId}", { ...ch(id), body: { [mix]: { volume: v } } })),
  );

export const setChannelMute = (id: ChannelId, mix: Mix, muted: boolean) =>
  run(`Mute ${id}`, () => api.PATCH("/api/v1/channels/{channelId}", { ...ch(id), body: { [mix]: { muted } } }));

export const renameChannel = (id: ChannelId, name: string) =>
  run("Rename", () => api.PATCH("/api/v1/channels/{channelId}", { ...ch(id), body: { name } }));

export const setMasterFader = (mix: MixId, volume: number) =>
  sendLatest(`master/${mix}`, volume, (v) => run("Set master", () => api.PATCH("/api/v1/master", { body: { [mix]: { volume: v } } })));

export const setMasterMute = (mix: MixId, muted: boolean) =>
  run("Mute master", () => api.PATCH("/api/v1/master", { body: { [mix]: { muted } } }));

export const renameStreamMix = (name: string) =>
  run("Rename", () => api.PATCH("/api/v1/master", { body: { streaming: { name } } }));

export const setChatMixBalance = (balance: number) =>
  sendLatest("chatmix", balance, (b) => run("ChatMix", () => api.PUT("/api/v1/chatmix", { body: { balance: b } })));

export const setChatMixPair = (side: "left" | "right", id: ChannelId) =>
  run("ChatMix channel", () => api.PUT("/api/v1/chatmix", { body: { [side]: id } }));

export const selectOutput = (id: string) => run("Select output", () => api.PUT("/api/v1/devices/output", { body: { id } }));
export const selectInput = (id: string) => run("Select microphone", () => api.PUT("/api/v1/devices/input", { body: { id } }));
export const refreshDevices = () => run("Refresh devices", () => api.POST("/api/v1/devices/refresh"));

export const routeApp = (pid: number, channel: ChannelId) =>
  run("Route app", () => api.PUT("/api/v1/sessions/{pid}/route", { params: { path: { pid } }, body: { channel } }));
export const resetApp = (pid: number) =>
  run("Reset app", () => api.DELETE("/api/v1/sessions/{pid}/route", { params: { path: { pid } } }));
export const resetAllApps = () => run("Reset all apps", () => api.POST("/api/v1/sessions/reset-routes"));

// ---------- EQ and presets ----------

export const patchEq = (id: ChannelId, body: EqUpdate) =>
  run("EQ", () => api.PATCH("/api/v1/channels/{channelId}/eq", { ...ch(id), body }));

/** Coalesced EQ edit for continuous controls; `key` names the control so different controls do not overwrite each other. */
export const patchEqLatest = (id: ChannelId, key: string, body: EqUpdate) =>
  sendLatest(`eq/${id}/${key}`, body, (b) => patchEq(id, b));

export const applyPreset = (id: ChannelId, presetId: string) =>
  run("Apply preset", () => api.PUT("/api/v1/channels/{channelId}/eq/preset", { ...ch(id), body: { presetId } }));

export const eqResponse = (id: ChannelId, points: number) =>
  api.GET("/api/v1/channels/{channelId}/eq/response", { params: { path: { channelId: id }, query: { points } } });

export const savePresetFrom = (id: ChannelId, name: string) =>
  run("Save preset", () => api.POST("/api/v1/presets", { body: { name, channel: id, fromChannel: id } }));

export const renamePreset = (presetId: string, name: string) =>
  run("Rename preset", () => api.PATCH("/api/v1/presets/{presetId}", { params: { path: { presetId } }, body: { name } }));

export const deletePreset = (presetId: string) =>
  run("Delete preset", () => api.DELETE("/api/v1/presets/{presetId}", { params: { path: { presetId } } }));

export const importSonar = (includeBuiltIn: boolean): Promise<S["SonarImportReport"] | undefined> =>
  run("Import from Sonar", () => api.POST("/api/v1/presets/import/sonar", { body: { includeBuiltIn } }));

// ---------- mic processing ----------

export const patchMic = (body: MicProcessingUpdate) =>
  run("Mic processing", () => api.PATCH("/api/v1/channels/mic/processing", { body }));

export const patchMicLatest = (key: string, body: MicProcessingUpdate) =>
  sendLatest(`mic/${key}`, body, (b) => patchMic(b));

export const resetMic = () => run("Reset mic chain", () => api.POST("/api/v1/channels/mic/processing/reset"));

// ---------- Windows device names ----------

export const renameDevice = (target: string, body: { name?: string; restore?: boolean }) =>
  target === "streaming"
    ? run("Rename in Windows", () => api.POST("/api/v1/master/streaming/rename-device", { body }))
    : run("Rename in Windows", () => api.POST("/api/v1/channels/{channelId}/rename-device", { ...ch(target as ChannelId), body }),
      );

export const checkHelper = () => run("Check helper", () => api.GET("/api/v1/device-names"));
export const setReapply = (reapplyOnStart: boolean) =>
  run("Re-apply setting", () => api.PATCH("/api/v1/device-names", { body: { reapplyOnStart } }));

// ---------- settings backup ----------

export const getSettings = () => run("Export settings", () => api.GET("/api/v1/settings"));
export const restoreSettings = (document: Record<string, never>) =>
  run("Restore settings", () => api.PUT("/api/v1/settings", { body: { document } }));
