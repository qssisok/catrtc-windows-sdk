// CatRTC addition to LiveKit local_audio_track.rs (Apache-2.0).
// Leave the transceiver, sender, SSRC and all unrelated encoding settings intact.
impl LocalAudioTrack {
    pub fn catrtc_audio_bitrate(&self, limit_bps: u32) -> Option<u64> {
        let sender = self.transceiver()?.sender();
        let mut params = sender.parameters();
        if params.encodings.len() != 1 {
            return None;
        }
        let current = params.encodings[0].max_bitrate;
        let requested = u64::from(limit_bps);
        if limit_bps == 0 || current == Some(requested) {
            return current;
        }
        params.encodings[0].max_bitrate = Some(requested);
        sender.set_parameters(params).ok()?;
        sender.parameters().encodings.first()?.max_bitrate
    }
}
