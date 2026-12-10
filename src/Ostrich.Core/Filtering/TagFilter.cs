namespace Ostrich.Core.Filtering;

/// <summary>
/// Decides which raw values of one tag are stored, in two stages, as in classic
/// process historians:
/// <list type="number">
/// <item><b>Exception</b>: drops values within <see cref="FilterSettings.ExcDev"/> of the last
/// value passed on. When a value passes after a quiet period, the value received just before
/// it is passed on too, so the start of the change is kept.</item>
/// <item><b>Compression (swinging door)</b>: holds the newest value and stores the held value
/// only when a straight line from the last stored value can no longer represent every value
/// in between within <see cref="FilterSettings.CompDev"/>.</item>
/// </list>
/// Quality changes are always stored. <see cref="Tick"/> adds the heartbeats (ExcMax, CompMax).
/// Not thread-safe: the caller serialises calls per tag.
/// </summary>
public sealed class TagFilter
{
    private FilterSettings _settings;
    private readonly int _tagId;

    // Exception stage.
    private TagValue? _excSent;        // last value passed to compression
    private TagValue? _excHeld;        // newest value received but not passed on

    // Compression stage.
    private TagValue? _archived;       // last stored value (A)
    private TagValue? _snapshot;       // newest value passed exception, not stored yet (H)
    private double _slopeHi = double.PositiveInfinity;
    private double _slopeLo = double.NegativeInfinity;

    public TagFilter(int tagId, FilterSettings settings)
    {
        _tagId = tagId;
        _settings = settings;
    }

    public int TagId => _tagId;

    public FilterSettings Settings => _settings;

    /// <summary>The newest value received (stored or not).</summary>
    public TagValue? Current => _excHeld ?? _snapshot ?? _archived;

    /// <summary>The last value stored.</summary>
    public TagValue? LastStored => _archived;

    /// <summary>Applies new settings. The held value is stored first so nothing is lost.</summary>
    public void Update(FilterSettings settings, ICollection<TagValue> output)
    {
        if (settings == _settings) return;
        Flush(output);
        _settings = settings;
    }

    /// <summary>Processes one value from the source. Values to store are added to <paramref name="output"/>.</summary>
    public void Process(TagValue value, ICollection<TagValue> output)
    {
        value = value with { TagId = _tagId };
        var mode = _settings.EffectiveMode;

        // Out-of-order or repeated timestamps: store values older than the newest as they are
        // (the database ignores exact duplicates) and leave the filter state alone.
        var newest = Current;
        if (newest is { } n && value.Timestamp <= n.Timestamp)
        {
            if (value.Timestamp < n.Timestamp) output.Add(value);
            return;
        }

        if (mode == LogMode.All)
        {
            Archive(value, output);
            _excSent = value;
            return;
        }

        if (mode == LogMode.OnChange)
        {
            var last = _snapshot ?? _archived;
            if (last is null || !last.Value.SameValueAs(value) || ElapsedSince(last.Value, value) >= _settings.CompMax)
                Archive(value, output);
            else
                _snapshot = null; // unchanged: nothing to hold, the stored value still describes it
            _excSent = value;
            return;
        }

        // Filtered (numeric): exception stage.
        if (PassesException(value))
        {
            if (_excHeld is { } held) Compress(held, output);
            _excHeld = null;
            _excSent = value;
            Compress(value, output);
        }
        else
        {
            _excHeld = value;
        }
    }

    /// <summary>
    /// Heartbeats, called periodically with the current time: passes on the current value when
    /// ExcMax has elapsed, and stores a value when CompMax has elapsed since the last stored one.
    /// </summary>
    public void Tick(DateTimeOffset now, ICollection<TagValue> output)
    {
        var mode = _settings.EffectiveMode;
        if (mode == LogMode.Filtered && _settings.ExcMax is { } excMax && _excSent is { } sent && now - sent.Timestamp >= excMax)
        {
            // Pass on the held value at its own time, or repeat the unchanged value now.
            var v = _excHeld ?? (sent.Quality.IsGood && now > sent.Timestamp ? sent.WithTimestamp(now) : (TagValue?)null);
            if (v is { } pass)
            {
                _excHeld = null;
                _excSent = pass;
                Compress(pass, output);
            }
        }

        if (_settings.CompMax is { } compMax && _archived is { } a && now - a.Timestamp >= compMax)
        {
            if (_snapshot is null && _excHeld is { } eh && mode == LogMode.Filtered)
            {
                _excHeld = null;
                _excSent = eh;
                Compress(eh, output);
            }
            if (_snapshot is { } h)
            {
                Archive(h, output);
            }
            else if (_archived is { } last && now - last.Timestamp >= compMax && last.HasValue && now > last.Timestamp)
            {
                // Flat signal (the source only reports changes): repeat the stored value now.
                var repeat = last.WithTimestamp(now);
                Archive(repeat, output);
                if (_excSent is { } s && s.Timestamp < now) _excSent = repeat;
            }
        }
    }

    /// <summary>Stores the held value (if any), e.g. before shutdown or a settings change.</summary>
    public void Flush(ICollection<TagValue> output)
    {
        if (_excHeld is { } held)
        {
            _excHeld = null;
            _excSent = held;
            if (_settings.EffectiveMode == LogMode.Filtered) Compress(held, output);
        }
        if (_snapshot is { } h) Archive(h, output);
    }

    /// <summary>
    /// Stores the held value, then a value-less marker with the given bad quality (for example
    /// Bad_NoCommunication when the source disconnects). The next good value is then always stored.
    /// </summary>
    public void MarkNoData(DateTimeOffset at, StatusCode quality, ICollection<TagValue> output)
    {
        Flush(output);
        if (_archived is { } a && a.Quality == quality && !a.HasValue) return; // already marked
        if (Current is { } c && at <= c.Timestamp) at = c.Timestamp.AddTicks(10); // keep time order (1 µs)
        var marker = TagValue.NoValue(_tagId, at, quality);
        Archive(marker, output);
        _excSent = marker;
    }

    private bool PassesException(in TagValue v)
    {
        if (_excSent is not { } sent) return true;
        if (sent.Quality != v.Quality) return true;
        if (!v.Quality.IsGood) return !sent.SameValueAs(v);
        if (v.Numeric is not { } x || sent.Numeric is not { } y) return true;
        if (Math.Abs(x - y) > _settings.ExcDev) return true;
        if (double.IsNaN(x) != double.IsNaN(y)) return true;
        return false;
    }

    private void Compress(TagValue p, ICollection<TagValue> output)
    {
        if (_archived is not { } a)
        {
            Archive(p, output);
            return;
        }

        // Quality changes, bad values and non-numbers are stored as they come, with the held value first.
        var prevQuality = (_snapshot ?? a).Quality;
        if (p.Quality != prevQuality || !p.Quality.IsGood || p.Numeric is not { } pv || double.IsNaN(pv) || double.IsInfinity(pv)
            || a.Numeric is not { } av || !a.Quality.IsGood)
        {
            if (_snapshot is { } h) Archive(h, output);
            Archive(p, output);
            return;
        }

        // Heartbeat: CompMax since the last stored value stores the held value.
        if (_settings.CompMax is { } compMax && p.Timestamp - a.Timestamp >= compMax && _snapshot is { } held)
        {
            Archive(held, output);
            a = _archived!.Value;
            av = a.Numeric!.Value;
        }

        var dt = Seconds(p.Timestamp - a.Timestamp);
        if (dt <= 0)
        {
            return;
        }

        if (_snapshot is null)
        {
            OpenDoor(av, pv, dt);
            _snapshot = p;
            return;
        }

        if (p.Timestamp - a.Timestamp < _settings.CompMin)
        {
            // Too soon after the last stored value: hold, keeping the door from the values so far.
            NarrowDoor(av, pv, dt);
            _snapshot = p;
            return;
        }

        var slope = (pv - av) / dt;
        var tol = 1e-9 * Math.Max(1.0, Math.Abs(slope));
        if (slope > _slopeHi + tol || slope < _slopeLo - tol)
        {
            // The line A→P would miss a value in between by more than CompDev: store the held value.
            var h = _snapshot.Value;
            Archive(h, output);
            var hv = h.Numeric!.Value;
            var dt2 = Seconds(p.Timestamp - h.Timestamp);
            if (dt2 <= 0) return;
            OpenDoor(hv, pv, dt2);
            _snapshot = p;
        }
        else
        {
            NarrowDoor(av, pv, dt);
            _snapshot = p;
        }
    }

    private void OpenDoor(double av, double pv, double dt)
    {
        var dev = _settings.CompDev;
        _slopeHi = (pv + dev - av) / dt;
        _slopeLo = (pv - dev - av) / dt;
    }

    private void NarrowDoor(double av, double pv, double dt)
    {
        var dev = _settings.CompDev;
        _slopeHi = Math.Min(_slopeHi, (pv + dev - av) / dt);
        _slopeLo = Math.Max(_slopeLo, (pv - dev - av) / dt);
    }

    private void Archive(TagValue v, ICollection<TagValue> output)
    {
        output.Add(v);
        _archived = v;
        _snapshot = null;
        _slopeHi = double.PositiveInfinity;
        _slopeLo = double.NegativeInfinity;
    }

    private static TimeSpan ElapsedSince(in TagValue from, in TagValue to) => to.Timestamp - from.Timestamp;

    private static double Seconds(TimeSpan t) => t.Ticks / (double)TimeSpan.TicksPerSecond;
}
