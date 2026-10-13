//! Channel ids and preset categories.

/// The six mixer channels. Game..Aux are app-facing inputs, Mic is the processed microphone, Stream is the streaming mix.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum ChannelId {
    Game,
    Chat,
    Media,
    Aux,
    Mic,
    Stream,
}

impl ChannelId {
    pub const ALL: [ChannelId; 6] = [Self::Game, Self::Chat, Self::Media, Self::Aux, Self::Mic, Self::Stream];
    pub const APP: [ChannelId; 4] = [Self::Game, Self::Chat, Self::Media, Self::Aux];
    /// Channels with an EQ, in API order.
    pub const EQ: [ChannelId; 5] = [Self::Game, Self::Chat, Self::Media, Self::Aux, Self::Mic];
    /// Channels of the API (`ApiChannelId`), in display order.
    pub const API: [ChannelId; 5] = Self::EQ;

    /// The declared name, as written in settings files ("Game") and used as the default display name.
    pub fn name(self) -> &'static str {
        match self {
            Self::Game => "Game",
            Self::Chat => "Chat",
            Self::Media => "Media",
            Self::Aux => "Aux",
            Self::Mic => "Mic",
            Self::Stream => "Stream",
        }
    }

    /// The wire id ("game"). Stream has none in the API; "stream" is returned for completeness.
    pub fn wire(self) -> &'static str {
        match self {
            Self::Game => "game",
            Self::Chat => "chat",
            Self::Media => "media",
            Self::Aux => "aux",
            Self::Mic => "mic",
            Self::Stream => "stream",
        }
    }

    /// Exact, case-sensitive API id ("game".."mic"); "stream" is not an API channel.
    pub fn parse_api(s: &str) -> Option<ChannelId> {
        Self::API.into_iter().find(|c| c.wire() == s)
    }

    /// Settings-file enum name, any letter case ("Game", "game", "GAME").
    pub fn parse_file(s: &str) -> Option<ChannelId> {
        Self::ALL.into_iter().find(|c| c.name().eq_ignore_ascii_case(s))
    }

    pub fn is_app(self) -> bool {
        matches!(self, Self::Game | Self::Chat | Self::Media | Self::Aux)
    }

    pub fn has_eq(self) -> bool {
        self.is_app() || self == Self::Mic
    }

    pub fn category(self) -> Category {
        if self == Self::Mic {
            Category::Mic
        } else {
            Category::Channel
        }
    }

    pub fn index(self) -> usize {
        self as usize
    }
}

/// Preset category: channel presets (Game..Aux, with the EQ's safety limiter) and mic presets (the mic EQ, never limited).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Category {
    Channel,
    Mic,
}

impl Category {
    pub fn wire(self) -> &'static str {
        match self {
            Self::Channel => "channel",
            Self::Mic => "mic",
        }
    }
}
