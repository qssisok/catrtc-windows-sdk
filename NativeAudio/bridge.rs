// CatRTC addition to LiveKit FFI room_apis/server/mod.rs (Apache-2.0).
// Only touch a local audio track with the exact published SID. Never hold
// a handle shard lock across WebRTC calls. A zero limit means read-only.
//
// SAFETY: sid must point to len valid bytes for the duration of this call.
#[no_mangle]
pub unsafe extern "C" fn catrtc_audio_bitrate(sid: *const u8, len: usize, limit_bps: u32) -> u32 {
    if sid.is_null() || !(1..=128).contains(&len)
        || !(limit_bps == 0 || (6000..=510000).contains(&limit_bps)) {
        return 0;
    }
    let sid = unsafe { std::slice::from_raw_parts(sid, len) };
    let track = crate::FFI_SERVER.ffi_handles.iter().find_map(|entry| {
        let ffi = entry.value().downcast_ref::<room::FfiTrack>()?;
        match &ffi.track {
            livekit::prelude::Track::LocalAudio(track)
                if track.sid().to_string().as_bytes() == sid => Some(track.clone()),
            _ => None,
        }
    });
    track.and_then(|t| t.catrtc_audio_bitrate(limit_bps))
        .and_then(|rate| u32::try_from(rate).ok()).unwrap_or(0)
}
