// CatRTC addition to LiveKit peer_transport.rs (Apache-2.0).
// The single-PC client offers the downlink. Offer generic audio NACK only for
// Opus in the current audio section. SFU must also accept it in its answer.
fn catrtc_offer_opus_nack(sdp: &str) -> String {
    let eol = if sdp.contains("\r\n") { "\r\n" } else { "\n" };
    let mut result = String::with_capacity(sdp.len());
    let lines: Vec<_> = sdp.lines().collect();
    let mut i = 0;
    while i < lines.len() {
        let mut end = i + 1;
        while end < lines.len() && !lines[end].starts_with("m=") {
            end += 1;
        }
        let section = &lines[i..end];
        let audio = lines[i].starts_with("m=audio ") && !section.contains(&"a=inactive");
        for line in section {
            result.push_str(line);
            result.push_str(eol);
            if !audio { continue; }
            let Some(map) = line.strip_prefix("a=rtpmap:") else { continue };
            let mut fields = map.split_ascii_whitespace();
            let (Some(pt), Some(codec)) = (fields.next(), fields.next()) else { continue };
            if !codec.eq_ignore_ascii_case("opus/48000/2") || !pt.bytes().all(|b| b.is_ascii_digit()) {
                continue;
            }
            let fb = format!("a=rtcp-fb:{pt} nack");
            if !section.iter().any(|s| s.trim() == fb || s.trim() == "a=rtcp-fb:* nack") {
                result.push_str(&fb);
                result.push_str(eol);
            }
        }
        i = end;
    }
    result
}

#[cfg(test)]
#[test]
fn catrtc_opus_nack_scoped_and_idempotent() {
    let sdp = "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 109 63\r\na=rtpmap:109 opus/48000/2\r\na=rtpmap:63 red/48000/2\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=rtpmap:111 opus/48000/2\r\na=rtcp-fb:111 nack\r\nm=video 9 UDP/TLS/RTP/SAVPF 109\r\na=rtpmap:109 VP8/90000\r\n";
    let after = catrtc_offer_opus_nack(sdp);
    assert_eq!(after, sdp.replacen("opus/48000/2\r\n", "opus/48000/2\r\na=rtcp-fb:109 nack\r\n", 1));
    assert_eq!(after, catrtc_offer_opus_nack(&after));
}
