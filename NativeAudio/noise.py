"""Build the unmodified Xiph RNNoise v0.1 model in a private library."""
import hashlib
import subprocess
import tarfile
import tempfile
from pathlib import Path

URL = 'https://codeload.github.com/xiph/rnnoise/tar.gz/refs/tags/v0.1'
SHA256 = '488f6d6eb5f021f18e14fd194150b264bd1798b24f3ac8d54a778ab95aebff61'


def build(archive, output, platform):
    if not archive.exists():
        subprocess.run(['curl', '-fsSL', '--retry', '3', '-o', str(archive), URL], check=True)
    if hashlib.sha256(archive.read_bytes()).hexdigest() != SHA256:
        raise ValueError('Unexpected RNNoise archive digest')
    with tempfile.TemporaryDirectory(dir=output.parent) as work:
        with tarfile.open(archive) as tar:
            tar.extractall(work, filter='data')
        root = Path(work, 'rnnoise-0.1')
        flags = ['-std=gnu99', '-O2', '-ffp-contract=off', '-D_USE_MATH_DEFINES',
                 '-DRNNOISE_BUILD', '-Iinclude']
        if platform == 'win-x64':
            library = output / 'catrtc_rnnoise.dll'
            flags += ['-shared', '-DWIN32', '-DDLL_EXPORT']
        elif platform == 'mac-arm64':
            library = output / 'libcatrtc_rnnoise.dylib'
            flags += ['-dynamiclib', '-fvisibility=hidden', '-mmacosx-version-min=11.0',
                      '-Wl,-install_name,@rpath/' + library.name]
        else:
            raise ValueError(platform)
        sources = ['src/' + name + '.c' for name in
                   ('denoise', 'rnn', 'rnn_data', 'pitch', 'kiss_fft', 'celt_lpc')]
        subprocess.run(['clang', *flags, *sources, '-o', library.name], cwd=root, check=True)
        (root / library.name).replace(library)
        notice = ('RNNoise v0.1 (including bundled model and FFT), Xiph.Org Foundation\n'
                  'Copyright (c) 2007-2008 CSIRO\n' + (root / 'COPYING').read_text())
        info = dict(url=URL, sha256=SHA256,
                    model_sha256=hashlib.sha256((root / 'src' / 'rnn_data.c').read_bytes()).hexdigest(),
                    compiler=subprocess.check_output(['clang', '--version'], text=True).splitlines()[0],
                    flags=flags)
        return library, notice, info
