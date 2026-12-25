use std::{
    collections::HashSet,
    net::{IpAddr, Ipv4Addr, SocketAddr},
};
fn unicast(ip: IpAddr) -> bool {
    let ip = ip.to_canonical();
    if ip.is_loopback() || ip.is_unspecified() || ip.is_multicast() {
        return false;
    }
    match ip {
        IpAddr::V4(v) => (1..224).contains(&v.octets()[0]),
        IpAddr::V6(_) => true,
    }
}
/// Additional max-bundle host candidates only. The caller adds originals first.
pub fn fallbacks(advertised: &[SocketAddr], configured: &[SocketAddr]) -> Vec<SocketAddr> {
    let mut seen: HashSet<_> = advertised.iter().copied().collect();
    let mut out = vec![];
    let mut add = |ip, port| {
        for p in [port, 9002] {
            let addr = SocketAddr::new(ip, p);
            if p != 0 && unicast(ip) && seen.insert(addr) {
                out.push(addr)
            }
        }
    };
    for ep in advertised {
        if let IpAddr::V6(v) = ep.ip() {
            let b = v.octets();
            if b[..4] == [32, 1, 0, 0] {
                add(
                    Ipv4Addr::new(!b[12], !b[13], !b[14], !b[15]).into(),
                    !u16::from_be_bytes([b[10], b[11]]),
                );
            }
        }
    }
    for ep in configured {
        add(ep.ip(), ep.port())
    }
    out
}
