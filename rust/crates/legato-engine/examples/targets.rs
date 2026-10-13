//! Prints the endpoints, the VAC line map and the streams the engine would open for a monitor output and a mic, without
//! opening anything. `cargo run -p legato-engine --example targets -- [output-id] [mic-id]`

#[cfg(windows)]
fn main() {
    use legato_core::devices::{self, Flow};
    use legato_core::model::ChannelId;
    use legato_engine::endpoints::WasapiEndpoints;
    use legato_platform::EndpointSource;

    let args: Vec<String> = std::env::args().skip(1).collect();
    let src = WasapiEndpoints;
    let all = src.endpoints();
    for e in &all {
        println!("{:?} {} {:<45} {:?}", e.flow, if e.active { "active  " } else { "inactive" }, e.friendly_name, e.id);
    }
    let map = devices::map_vac(&all);
    println!("\nVAC map ({}), problems: {:?}", map.backend, map.problems);
    for c in &map.channels {
        let name = |e: &Option<devices::EndpointInfo>| e.as_ref().map(|e| e.friendly_name.clone()).unwrap_or_default();
        println!("  {:<6} line {}: render {:?} / capture {:?}", c.channel.name(), c.line, name(&c.render), name(&c.capture));
    }
    let outs = devices::real_devices(&all, Flow::Render, &map);
    let ins = devices::real_devices(&all, Flow::Capture, &map);
    let dout = src.default_endpoint(Flow::Render).filter(|i| !map.is_vac(i));
    let din = src.default_endpoint(Flow::Capture).filter(|i| !map.is_vac(i));
    let monitor = devices::resolve(&outs, args.first().map(String::as_str), None, dout.as_deref());
    let mic = devices::resolve(&ins, args.get(1).map(String::as_str), None, din.as_deref());
    let cap = |c: ChannelId| map.get(c).and_then(|x| x.capture.as_ref()).filter(|e| e.active).map(|e| e.friendly_name.clone());
    let ren = |c: ChannelId| map.get(c).and_then(|x| x.render.as_ref()).filter(|e| e.active).map(|e| e.friendly_name.clone());
    println!("\nStreams the engine would open:");
    for c in ChannelId::APP {
        println!("  Capture{:<6} {:?}", c.name(), cap(c));
    }
    println!("  CaptureMic    {:?}", mic.map(|d| &d.friendly_name));
    println!("  OutputMonitor {:?}", monitor.map(|d| &d.friendly_name));
    println!("  OutputStream  {:?}", ren(ChannelId::Stream));
    println!("  OutputMic     {:?}", ren(ChannelId::Mic));
}

#[cfg(not(windows))]
fn main() {}
