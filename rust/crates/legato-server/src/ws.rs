//! /api/v1/events (API.md "Events"): the snapshot, then deltas and meter frames. Client messages are ignored. Close codes:
//! 1013 when the client fell behind on state events, 1001 when the server stops.

use crate::http::{App, WS_PROTOCOL};
use axum::extract::ws::{CloseFrame, Message, WebSocket};
use axum::http::request::Parts;
use axum::response::{IntoResponse, Response};
use futures_util::{SinkExt, StreamExt};
use std::sync::atomic::Ordering;
use std::sync::Arc;

pub async fn events(app: Arc<App>, parts: &mut Parts, _path: &str) -> Response {
    let upgrade = match crate::api::ws_upgrade(parts).await {
        Ok(u) => u,
        Err(r) => return r,
    };
    let meters = !parts.uri.query().unwrap_or("").split('&').any(|kv| {
        let (k, v) = kv.split_once('=').unwrap_or((kv, ""));
        k.eq_ignore_ascii_case("meters") && v.eq_ignore_ascii_case("false")
    });
    upgrade.protocols([WS_PROTOCOL]).on_upgrade(move |socket| session(app, socket, meters)).into_response()
}

async fn session(app: Arc<App>, socket: WebSocket, meters: bool) {
    let (id, mut rx, overflow) = {
        let mut m = app.lock();
        m.refresh_sessions(); // so the snapshot has current sessions
        m.publish();
        m.subscribe(meters)
    };
    let (mut sink, mut stream) = socket.split();
    loop {
        tokio::select! {
            frame = rx.recv() => match frame {
                Some(text) => {
                    if sink.send(Message::Text(text.into())).await.is_err() {
                        break;
                    }
                }
                None => {
                    let (code, reason) = if overflow.load(Ordering::SeqCst) { (1013, "Fell behind; reconnect") } else { (1001, "Server stopping") };
                    let _ = sink.send(Message::Close(Some(CloseFrame { code, reason: reason.into() }))).await;
                    break;
                }
            },
            msg = stream.next() => match msg {
                None | Some(Err(_)) | Some(Ok(Message::Close(_))) => break,
                Some(Ok(_)) => {} // ignored
            },
        }
    }
    app.lock().unsubscribe(id);
}
