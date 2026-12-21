// CatRTC addition to LiveKit RemoteAudioTrack (Apache-2.0).
impl RemoteAudioTrack {
    pub fn catrtc_audio_jitter(&self, ms: u32) -> bool {
        let Some(transceiver) = self.transceiver() else { return false };
        transceiver.receiver().catrtc_audio_jitter(ms);
        true
    }
}
