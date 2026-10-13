import { IconBroadcast, IconDeviceGamepad2, IconHeadphones, IconMessageCircle, IconMicrophone, IconMusic } from "@tabler/icons-preact";

/** The channel's role glyph, drawn in its ink: the same five glyphs on strips and on the routing view's channel nodes. */
const ICONS = {
  game: IconDeviceGamepad2,
  chat: IconMessageCircle,
  media: IconMusic,
  aux: IconBroadcast,
  mic: IconMicrophone,
  master: IconHeadphones,
} as const;

export function ChannelIcon({ id, size = 16 }: { id: string; size?: number }) {
  const I = ICONS[id as keyof typeof ICONS];
  return I ? <I class="strip-icon" size={size} stroke={1.5} aria-hidden="true" /> : null;
}
