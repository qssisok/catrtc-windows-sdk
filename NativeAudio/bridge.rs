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

// SAFETY: sid must point to len valid bytes for the duration of this call.
// A subscription SID can be shared by two rooms in one process. Fail closed
// on ambiguous matches, so a floor cannot affect another receiver.
#[no_mangle]
pub unsafe extern "C" fn catrtc_audio_jitter(sid: *const u8, len: usize, minimum_ms: u32) -> u32 {
    if sid.is_null() || !(1..=128).contains(&len) || minimum_ms > 200 {
        return 0;
    }
    let sid = unsafe { std::slice::from_raw_parts(sid, len) };
    let track = {
        let mut matches = crate::FFI_SERVER.ffi_handles.iter().filter_map(|entry| {
            let ffi = entry.value().downcast_ref::<room::FfiTrack>()?;
            match &ffi.track {
                livekit::prelude::Track::RemoteAudio(track)
                    if track.sid().to_string().as_bytes() == sid => Some(track.clone()),
                _ => None,
            }
        });
        let first = matches.next();
        if matches.next().is_some() { return 0; }
        first
    };
    u32::from(track.is_some_and(|t| t.catrtc_audio_jitter(minimum_ms)))
}
