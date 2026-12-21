// CatRTC addition to libwebrtc RtpReceiver (Apache-2.0).
// Keep WebRTC's adaptive NetEq enabled. Zero releases the application floor.
impl RtpReceiver {
    pub fn catrtc_audio_jitter(&self, ms: u32) {
        self.handle.sys_handle.set_jitter_buffer_minimum_delay(ms != 0, f64::from(ms) / 1000.0);
    }
}
