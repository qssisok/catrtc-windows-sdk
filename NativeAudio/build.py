"""Build a separate, pinned LiveKit FFI with the CatRTC audio media extensions."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import zipfile

import noise

BASE = Path(__file__).resolve().parent
UPSTREAM = 'c0de3bc4c1c129b1e5a420f80bbffa0b4595396c'
WEBRTC = 'webrtc-a545de4'
TARGETS = {
    'win-x64': ('x86_64-pc-windows-msvc', 'livekit_ffi.dll', '862403fcb248c7d8803487e4c22b8821c6130e89100cb9c69be95ef45ff46146'),
    'mac-arm64': ('aarch64-apple-darwin', 'liblivekit_ffi.dylib', '153a1f1a268b812b4a501deda6505037f29481691efec52be817f560ff09e206')
}


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def run(*args):
    subprocess.run(args, check=True)


def main(sdk, output, platform):
    target, library, digest = TARGETS[platform]
    output.mkdir(parents=True, exist_ok=True)
    model, license_text, noise_info = noise.build(sdk.parent / 'rnnoise-v0.1.tar.gz', output, platform)
    os.chdir(sdk)
    rev = subprocess.check_output(['git', 'rev-parse', 'HEAD'], text=True).strip()
    if rev != UPSTREAM:
        raise ValueError('Use the exact LiveKit revision pinned in the workflow')
    for destination, source in [
        ('livekit/src/room/track/local_audio_track.rs', 'sender.rs'),
        ('livekit/src/room/track/remote_audio_track.rs', 'receiver.rs'),
        ('libwebrtc/src/rtp_receiver.rs', 'delay.rs'),
        ('livekit-ffi/src/room_apis/server/mod.rs', 'bridge.rs')
    ]:
        path = Path(destination)
        text = path.read_text(encoding='utf8')
        addition = (BASE / source).read_text(encoding='utf8')
        if addition.strip() not in text:
            path.write_text(text + '\n' + addition, encoding='utf8')
    # Required FFI fields normally coerce omitted WebRTC measurements to zero.
    # Reserve out-of-range values so the SDK can omit unavailable metrics.
    stats = Path('libwebrtc/src/stats.rs')
    text = stats.read_text(encoding='utf8')
    if 'catrtc_missing_seconds' not in text:
        for field, marker in [('jitter_buffer_delay: f64', 'seconds'),
                              ('jitter_buffer_target_delay: f64', 'seconds'),
                              ('jitter_buffer_emitted_count: u64', 'count'),
                              ('retransmitted_bytes_sent: u64', 'count'),
                              ('nack_count: u32', 'nack')]:
            key = '        pub ' + field + ','
            if key not in text:
                raise ValueError('Unrecognized stats field ' + key)
            attr = '        #[serde(default = "crate::stats::catrtc_missing_' + marker + '")]\n'
            text = text.replace(key, attr + key, 1)
        stats.write_text(text + '''
fn catrtc_missing_seconds() -> f64 { -1.0 }
fn catrtc_missing_count() -> u64 { u64::MAX }
fn catrtc_missing_nack() -> u32 { u32::MAX }
''', encoding='utf8')
    helper = BASE / 'opus_feedback.rs'
    tests = output.parent / ('feedback.exe' if platform == 'win-x64' else 'feedback')
    run('rustc', '--edition=2021', '--test', str(helper), '-o', str(tests))
    run(str(tests))
    transport = Path('livekit/src/rtc_engine/peer_transport.rs')
    text = transport.read_text(encoding='utf8')
    if 'fn catrtc_offer_opus_nack(' not in text:
        marker = 'let stereo_munged = Self::munge_stereo_for_audio(&sdp);'
        initial = 'inner.pending_initial_offer = Some(offer.clone());'
        if text.count(marker) != 1 or text.count(initial) != 1:
            raise ValueError('Unrecognized upstream offer path')
        text = text.replace(marker, 'let stereo_munged = catrtc_offer_opus_nack(&Self::munge_stereo_for_audio(&sdp));')
        text = text.replace(initial, """let offer = SessionDescription::parse(
            &catrtc_offer_opus_nack(&offer.to_string()), offer.sdp_type()
        ).unwrap_or(offer);
        inner.pending_initial_offer = Some(offer.clone());""")
        transport.write_text(text + '\n' + helper.read_text(encoding='utf8'), encoding='utf8')
    name = 'webrtc-' + platform + '-release.zip'
    url = 'https://github.com/livekit/rust-sdks/releases/download/' + WEBRTC + '/' + name
    archive = sdk.parent / name
    if not archive.exists() or sha(archive) != digest:
        run('curl', '-fsSL', '--retry', '3', '-o', str(archive), url)
    if sha(archive) != digest:
        raise ValueError('Unexpected WebRTC archive digest')
    with zipfile.ZipFile(archive) as package:
        package.extractall(sdk.parent / 'webrtc')
    location, = (sdk.parent / 'webrtc').rglob('webrtc.ninja')
    os.environ['LK_CUSTOM_WEBRTC'] = str(location.parent)
    os.environ.update(CARGO_PROFILE_RELEASE_LTO='false', CARGO_PROFILE_RELEASE_CODEGEN_UNITS='16')
    if platform == 'mac-arm64':
        os.environ['MACOSX_DEPLOYMENT_TARGET'] = '11.0'
    run('cargo', 'rustc', '--locked', '--package', 'livekit-ffi', '--lib', '--crate-type',
        'cdylib', '--release', '--target', target)
    result = output / library.replace('livekit_ffi', 'catrtc_livekit_ffi')
    shutil.copyfile(Path('target', target, 'release', library), result)
    notices = ['LiveKit Rust SDK / LiveKit FFI 0.14.0. CatRTC modified local_audio_track.rs, remote_audio_track.rs, room_apis/server/mod.rs, peer_transport.rs, rtp_receiver.rs and stats.rs.',
               'Changes and build files are in NativeAudio/ of the CatRTC Windows SDK.', license_text]
    for license_file in ['LICENSE', 'livekit-ffi/WEBRTC_LICENSE.md', 'yuv-sys/libyuv/LICENSE']:
        notices.append(Path(license_file).read_text(encoding='utf8'))
    (output / 'THIRD-PARTY-NOTICES.txt').write_text('\n\n'.join(notices), encoding='utf8')
    manifest = dict(rnnoise=noise_info, upstream=UPSTREAM, webrtc_url=url, webrtc_sha256=digest,
                    rust=subprocess.check_output(['rustc', '-V'],text=True).strip(),
                    lock_sha256=sha(Path('Cargo.lock')), target=target,
                    source={p:sha(BASE/p) for p in ['build.py','noise.py','sender.rs','receiver.rs','delay.rs','bridge.rs','opus_feedback.rs']},
                    files={p.name:sha(p) for p in [result, model, output/'THIRD-PARTY-NOTICES.txt']})
    (output / 'build.json').write_text(json.dumps(manifest, indent=2), encoding='utf8')
    print(json.dumps(manifest))


if __name__ == '__main__':
    main(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve(), sys.argv[3])
