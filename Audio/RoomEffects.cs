namespace Keke.CatRTC.Net.Audio;

/// <summary>Local-only short sound effects. Called under the RoomMusic mixer lock.
/// A slot reservation makes stop, replacement and room teardown win over a pending decode.</summary>
internal sealed class RoomEffects
{
    private readonly Clip?[] _slots = new Clip?[8];

    internal sealed class Clip(string key, int loops, int volume)
    {
        internal readonly string Key = key;
        internal int Position, Loops = loops, Volume = volume;
        internal short[]? Samples;
    }

    private int Find(string key)
    {
        for (int i = 0; i < _slots.Length; i++)
            if (_slots[i]?.Key == key) return i;
        return -1;
    }

    internal Clip? Reserve(string key, int loops, int volume)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || loops is 0 or < -1 || volume is < 0 or > 100)
            return null;
        int slot = Find(key);
        if (slot < 0) slot = Array.IndexOf(_slots, null);
        return slot < 0 ? null : _slots[slot] = new Clip(key, loops, volume);
    }

    internal bool Finish(Clip clip, short[]? samples)
    {
        int slot = Find(clip.Key);
        if (slot < 0 || !ReferenceEquals(_slots[slot], clip)) return false;
        if (samples == null || samples.Length == 0 || (samples.Length & 1) != 0)
        {
            _slots[slot] = null;
            return false;
        }
        clip.Samples = samples;
        return true;
    }

    internal void Update(string key, int? volume)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        int index = Find(key);
        if (index < 0) return;
        if (volume.HasValue) _slots[index]!.Volume = Math.Clamp(volume.Value, 0, 100);
        else _slots[index] = null;
    }

    internal void StopAll() => Array.Clear(_slots);

    internal int Render(Span<int> mix, int channels)
    {
        int valid = 0;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i] is not { Samples: { } pcm } clip) continue;
            for (int j = 0; j < mix.Length; j += channels)
            {
                int left = pcm[clip.Position++], right = pcm[clip.Position++];
                if (channels == 1) mix[j] += (left + right) * clip.Volume / 200;
                else
                {
                    mix[j] += left * clip.Volume / 100;
                    mix[j + 1] += right * clip.Volume / 100;
                }
                if (clip.Volume > 0) valid = Math.Max(valid, j + channels);
                if (clip.Position != pcm.Length) continue;
                clip.Position = 0;
                if (clip.Loops > 0 && --clip.Loops == 0)
                {
                    _slots[i] = null;
                    break;
                }
            }
        }
        return valid;
    }
}
