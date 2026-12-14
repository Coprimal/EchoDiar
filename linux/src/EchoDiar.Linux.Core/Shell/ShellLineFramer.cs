namespace EchoDiar.Linux.Core.Shell;

/// <summary>
/// Splits the shell helper's byte stream into lines (without their newline), never buffering more than
/// <see cref="ShellHelperContract.MaxLineBytes"/> of one line: the rest of a longer line is dropped up to its newline and
/// counted in <see cref="OversizeLines"/>, and the next line is read normally. Empty lines are dropped. Not thread-safe:
/// one reader loop owns it.
/// </summary>
public sealed class ShellLineFramer
{
    private byte[] _buffer = new byte[4096];
    private int _length;
    private bool _skipping;

    /// <summary>How many lines were dropped for being longer than <see cref="ShellHelperContract.MaxLineBytes"/>.</summary>
    public int OversizeLines { get; private set; }

    /// <summary>Adds received bytes; returns the lines they complete, in order.</summary>
    public List<byte[]> Push(ReadOnlySpan<byte> data)
    {
        var lines = new List<byte[]>();
        while (!data.IsEmpty)
        {
            var newline = data.IndexOf((byte)'\n');
            var part = newline < 0 ? data : data[..newline];
            if (!_skipping)
            {
                if (_length + part.Length > ShellHelperContract.MaxLineBytes)
                {
                    _skipping = true;
                    _length = 0;
                    OversizeLines++;
                }
                else
                {
                    Append(part);
                }
            }
            if (newline < 0) break;
            if (!_skipping && _length > 0) lines.Add(_buffer.AsSpan(0, _length).ToArray());
            _length = 0;
            _skipping = false;
            data = data[(newline + 1)..];
        }
        return lines;
    }

    private void Append(ReadOnlySpan<byte> part)
    {
        if (_length + part.Length > _buffer.Length)
            Array.Resize(ref _buffer, Math.Min(ShellHelperContract.MaxLineBytes, Math.Max(_buffer.Length * 2, _length + part.Length)));
        part.CopyTo(_buffer.AsSpan(_length));
        _length += part.Length;
    }
}
