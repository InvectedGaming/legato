import { useId } from "preact/hooks";
import * as cmd from "../lib/commands";
import { caps, devices, interactive } from "../lib/store";

/** Monitoring output or microphone picker. Lists only what GET /devices offers (virtual cables are never listed). */
export function DeviceSelect({ kind, label }: { kind: "output" | "input"; label: string }) {
  const id = useId();
  const d = devices.value;
  const list = kind === "output" ? d?.outputs ?? [] : d?.inputs ?? [];
  const selected = kind === "output" ? d?.selectedOutputId : d?.selectedInputId;
  const can = (caps.value?.deviceSelection ?? false) && interactive.value;
  const none = list.length === 0;
  return (
    <div class="device">
      <label class="field-label" for={id}>{label}</label>
      <select
        id={id}
        class="select"
        disabled={!can || none}
        value={selected ?? ""}
        onChange={(e) => {
          const v = (e.currentTarget as HTMLSelectElement).value;
          if (v) (kind === "output" ? cmd.selectOutput : cmd.selectInput)(v);
        }}
      >
        {(!selected || none) && (
          <option value="">{none ? (kind === "output" ? "No output devices" : "No microphones") : "Choose a device"}</option>
        )}
        {list.map((x) => (
          <option key={x.id} value={x.id}>
            {x.name}
            {x.isWindowsDefault ? " (Windows default)" : ""}
          </option>
        ))}
      </select>
    </div>
  );
}
