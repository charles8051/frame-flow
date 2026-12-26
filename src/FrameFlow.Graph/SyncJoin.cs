// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph.Core;

namespace FrameFlow.Graph;

/// <summary>
/// How a <see cref="SyncJoinNode{TPrimary, TSecondary, TOut}"/> decides which
/// retained secondary corresponds to a primary item's media time.
/// </summary>
public enum SyncMatch
{
    /// <summary>
    /// The secondary whose interval contains the primary's time
    /// (<c>From &lt;= t &lt; To</c>). For secondaries that carry a real
    /// duration — captions, subtitle cues, chapter marks.
    /// </summary>
    /// <remarks>
    /// A zero-width interval never matches under this policy, which is why
    /// point-valued secondaries (a detection stamped with the frame PTS it ran
    /// on) use <see cref="MostRecentAtOrBefore"/> instead.
    /// </remarks>
    Within,

    /// <summary>
    /// The newest secondary whose interval starts at or before the primary's
    /// time, subject to
    /// <see cref="SyncJoinNode{TPrimary, TSecondary, TOut}.MaxStaleness"/>.
    /// For point-valued secondaries — detections, gate state, diagnostics
    /// aggregates, control parameters.
    /// </summary>
    MostRecentAtOrBefore,
}

/// <summary>
/// Extracts media time from each side of a
/// <see cref="SyncJoinNode{TPrimary, TSecondary, TOut}"/>.
/// </summary>
/// <remarks>
/// <para>
/// Delegates rather than an <c>ITimestamped</c> constraint, following the
/// per-edge cloner precedent in ADR-0054. <see cref="IFrame"/> and
/// <see cref="IAudioBuffer"/> both carry <c>Timestamp</c>, but
/// <c>FrameFlow.Whisper.CaptionRef</c> does not — its time lives on the wrapped
/// <c>Caption</c> record — and <see cref="RefBox{T}"/> carries none at all. A
/// constraint would force public type changes on consumers to buy nothing the
/// delegate doesn't already give.
/// </para>
/// <para>
/// A point-valued secondary supplies <c>(t, t)</c>.
/// </para>
/// <para>
/// <b>Timelines.</b> The join follows the timeline of each input (ADR-0084). By default it reads
/// <see cref="IFrame.Timeline"/> or <see cref="IAudioBuffer.Timeline"/>, and an item that is
/// neither is on <see cref="TimelineId.None"/>. An item that carries its timeline some other way,
/// such as <c>FrameFlow.Whisper.CaptionRef</c>, names it through <see cref="PrimaryTimeline"/> or
/// <see cref="SecondaryTimeline"/>.
/// </para>
/// </remarks>
/// <param name="PrimaryTime">Media time of a primary item.</param>
/// <param name="SecondaryInterval">Media-time span a secondary item covers.</param>
public sealed record SyncJoinKeys<TPrimary, TSecondary>(
    Func<TPrimary, TimeSpan> PrimaryTime,
    Func<TSecondary, (TimeSpan From, TimeSpan To)> SecondaryInterval
)
    where TPrimary : class, IRefCounted
    where TSecondary : class, IRefCounted
{
    /// <summary>
    /// The timeline a primary item belongs to, or <see langword="null"/> to read it from
    /// <see cref="IFrame"/> or <see cref="IAudioBuffer"/>.
    /// </summary>
    public Func<TPrimary, TimelineId>? PrimaryTimeline { get; init; }

    /// <summary>
    /// The timeline a secondary item belongs to, or <see langword="null"/> to read it from
    /// <see cref="IFrame"/> or <see cref="IAudioBuffer"/>.
    /// </summary>
    public Func<TSecondary, TimelineId>? SecondaryTimeline { get; init; }

    internal TimelineId TimelineOfPrimary(TPrimary item) =>
        PrimaryTimeline is { } timeline ? timeline(item) : TimelineOf(item);

    internal TimelineId TimelineOfSecondary(TSecondary item) =>
        SecondaryTimeline is { } timeline ? timeline(item) : TimelineOf(item);

    private static TimelineId TimelineOf(IRefCounted item) =>
        item switch
        {
            IFrame frame => frame.Timeline,
            IAudioBuffer buffer => buffer.Timeline,
            _ => TimelineId.None,
        };
}

/// <summary>
/// Join operator contract: a primary item plus the secondary that corresponds
/// to it in media time, or <see langword="null"/> when nothing matched.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ownership.</b> The substrate holds a ref on both arguments across the
/// call and disposes them when it returns or throws. The operator disposes
/// neither. Returning <see langword="null"/> drops the primary.
/// </para>
/// <para>
/// <b>Returning an input forwards it.</b> A body may return
/// <paramref name="primary"/> or <paramref name="secondary"/> as its output;
/// the substrate detects that and forwards the same ref downstream rather than
/// releasing it. Return the input itself rather than its <c>AddRef()</c>:
/// <c>AddRef</c> returns the same instance (ADR-0080), so that too counts as a
/// pass-through and the extra ref leaks. Any other return value must be
/// freshly built, or be an
/// object the body holds apart from its inputs and has <c>AddRef</c>'d, because
/// both inputs are released once the body returns.
/// </para>
/// <para>
/// <b>No match emits.</b> <paramref name="secondary"/> being
/// <see langword="null"/> is an ordinary case, not a failure. A caption overlay
/// renders the bare frame; a gate emits <c>closed</c>. Dropping the primary
/// instead would blank a video branch for the seconds before the first
/// secondary arrives.
/// </para>
/// </remarks>
public delegate ValueTask<TOut?> SyncJoinOperator<in TPrimary, in TSecondary, TOut>(
    TPrimary primary,
    TSecondary? secondary,
    CancellationToken ct
)
    where TPrimary : class, IRefCounted
    where TSecondary : class, IRefCounted
    where TOut : class, IRefCounted;

/// <summary>
/// Two-input node that correlates a slow secondary stream onto a fast primary
/// stream by media time. The primary sets the cadence; the secondary is a
/// lookup over a retention window.
/// </summary>
/// <remarks>
/// <para>
/// <b>Cadence.</b> Every primary item fires the body exactly once, paired with
/// the secondary selected by <see cref="MatchPolicy"/> or with
/// <see langword="null"/>. Secondary arrivals never fire the body on their own;
/// they only update the window.
/// </para>
/// <para>
/// <b>The window is secondary retention, not primary buffering.</b> A primary
/// item is never held waiting for a secondary that has not arrived — it is
/// matched against what the window already holds and emitted immediately.
/// <see cref="SyncMatch.Within"/> therefore requires the secondary to *lead*
/// the primary, which is what an upstream lookahead buffer (ADR-0047)
/// establishes. Consumers whose secondary lags use
/// <see cref="SyncMatch.MostRecentAtOrBefore"/>.
/// </para>
/// <para>
/// <b>Termination.</b> Primary EOS stops the join emitting, but the pump keeps
/// reading the secondary and discarding what arrives. It has to: a secondary
/// upstream holding more than the edge's free capacity blocks in
/// <c>WriteAsync</c> forever if nobody drains it, and the graph would never
/// complete. A finite secondary therefore ends this pump on its own; an
/// unbounded one keeps it alive until the graph token fires. A secondary held on
/// <see cref="MaxLead"/> is released at primary EOS and discarded with the rest.
/// </para>
/// <para>
/// The pump does not cancel the graph on clean primary EOS. The join sits on
/// one branch of a wider topology and its primary ending says nothing about the
/// others — in a media graph, video EOS is not audio EOS.
/// </para>
/// <para>
/// Secondary EOS does not end the join. Retained entries stay matchable until
/// they age out of the window.
/// </para>
/// <para>
/// <b>Timelines.</b> The join follows the timeline of each input separately (ADR-0084,
/// decision 5), and never compares one input's timeline with the other's, because the two need
/// not come from the same player. A primary on a new timeline releases every secondary the window
/// holds, since each was retained to match the timeline the primary left; on a timeline it
/// continues, a step back in its time is not a break. A secondary on a new timeline releases the
/// secondaries retained from the one before. An item on <see cref="TimelineId.None"/> belongs to
/// the timeline being followed, and a primary on <see cref="TimelineId.None"/> keeps the
/// backward-step rule under <see cref="Window"/>. <see cref="SyncJoinKeys{TPrimary, TSecondary}"/>
/// says where the join reads each item's timeline.
/// </para>
/// <para>
/// The join does not pair one input's break with the other's: that would compare their timelines,
/// and two independent inputs break at unrelated times. Each input's own break releases what it
/// shows to be left behind. Between the two breaks the join matches by time, as it does without
/// timelines, so a secondary of one timeline can match a primary of another where their times meet.
/// When the secondary leads, as <see cref="SyncMatch.Within"/> expects, its break comes first and
/// releases what the primary's last items on the old timeline would have matched; the primary's
/// break then releases the secondaries that arrived ahead of it, so its first items on the new
/// timeline match nothing until a secondary arrives after that. When the secondary lags, the
/// primary's break releases the window, and secondaries still arriving from the old timeline can
/// match by time until the secondary's own break releases them. This only concerns a graph that
/// outlives a break, such as one fed through a channel. A join inside a player's own graph sees
/// none, since every break starts a new run, and each run starts with an empty window.
/// </para>
/// </remarks>
public sealed class SyncJoinNode<TPrimary, TSecondary, TOut>
    : IPumpableNode,
        IRequiresEveryInput,
        IHoldsItsSecondary,
        IDeclaresHolding
    where TPrimary : class, IRefCounted
    where TSecondary : class, IRefCounted
    where TOut : class, IRefCounted
{
    private readonly SecondaryWindow<TSecondary> _retained = new();

    public string Id { get; }
    public FailureResponse OnError { get; }
    public SyncJoinOperator<TPrimary, TSecondary, TOut> Body { get; }
    public SyncJoinKeys<TPrimary, TSecondary> Keys { get; }
    public SyncMatch MatchPolicy { get; }

    /// <summary>
    /// How far back the window retains secondaries. An entry is evicted once
    /// its <c>To</c> falls more than this behind the highest primary time seen.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a primary on <see cref="TimelineId.None"/>, one more than this behind the highest time
    /// seen is a discontinuity, such as a timestamp wrap or a restarted source. The window
    /// releases every secondary still live on the old timeline and continues from the new
    /// primary's time. Once a primary has named a timeline, a later primary that names one breaks
    /// only when the timeline changes, whatever its time does, and the window does the same then.
    /// The first primary to name a timeline is still judged by its time.
    /// </para>
    /// <para>
    /// After a break that goes back past where the old timeline's window began, and until the
    /// primary climbs back there, a secondary that arrives ahead of the primary and ends in that
    /// range is taken to be from the old timeline and released: it is still on the edge from
    /// before the break, and holding it on <see cref="MaxLead"/> would stop the reader until the
    /// primary reached it.
    /// </para>
    /// </remarks>
    public TimeSpan Window { get; }

    /// <summary>
    /// Under <see cref="SyncMatch.MostRecentAtOrBefore"/>, the oldest a match
    /// may be, measured from the secondary's <c>From</c> to the primary's time.
    /// Ignored by <see cref="SyncMatch.Within"/>.
    /// </summary>
    public TimeSpan MaxStaleness { get; }

    /// <summary>
    /// How far ahead of the primary the window may hold a secondary, or
    /// <see langword="null"/> for no limit. Past it, the join stops reading the
    /// secondary edge until the primary catches up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Window"/> bounds retention behind the primary and nothing else bounds it
    /// ahead. Without a lead, every secondary that arrives before the primary reaches its time
    /// is retained. A live camera joined as the secondary of a paused primary pins every frame
    /// it captures, which exhausts a decoder or hardware frame pool (#90).
    /// </para>
    /// <para>
    /// With a lead, a secondary whose <c>From</c> is more than this past the highest primary
    /// time seen is held rather than admitted, and the join stops reading the edge until the
    /// primary advances. The edge's overflow policy decides what upstream does:
    /// <see cref="EdgeOptions.Buffered(int)"/> makes the producer wait, and a dropping edge
    /// discards. Before any primary has arrived, the lead is measured from the earliest
    /// secondary retained. Primary EOS and graph teardown each release a held secondary.
    /// </para>
    /// <para>
    /// <b>A producer made to wait must not also feed the primary.</b> If one pump produces both
    /// sides and its secondary runs further ahead than the lead, the held edge blocks that
    /// pump, the primary stops arriving, and nothing releases the edge. Captions transcribed
    /// from audio and joined to video from the same demux pump can have this shape. Set the
    /// lead above the furthest the secondary can run ahead, or give the secondary edge a
    /// dropping policy.
    /// </para>
    /// <para>
    /// <b>Required for a frame secondary.</b> When <c>TSecondary</c> is an <see cref="IFrame"/>,
    /// the constructor refuses a <see langword="null"/> lead (ADR-0080, decision 8): each
    /// retained frame keeps its storage alive, and hardware or camera storage comes from a
    /// fixed pool.
    /// </para>
    /// <para>
    /// A held secondary is admitted by the join's secondary reader once the primary comes
    /// within the lead of it. Set the lead well above the primary's item interval, so an entry
    /// becomes admissible several primary items before it can match. With a lead of about one
    /// interval, a primary can reach a held entry's time before the reader has admitted it,
    /// and matches without it.
    /// </para>
    /// </remarks>
    public TimeSpan? MaxLead { get; }

    /// <summary>
    /// The most secondaries the window retains, or <see langword="null"/> for no count limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Window"/> and <see cref="MaxLead"/> are durations, and a duration does not
    /// bound a count: a variable-frame-rate secondary can put any number of items into either.
    /// A retained frame keeps its storage, and a fixed pool runs out of frames, not time
    /// (ADR-0081, decision 1).
    /// </para>
    /// <para>
    /// At the limit the join first releases every retained secondary that can no longer match.
    /// Under <see cref="SyncMatch.MostRecentAtOrBefore"/> that is every secondary at or before
    /// the primary except the newest, and the newest too once it is older than
    /// <see cref="MaxStaleness"/>. Under <see cref="SyncMatch.Within"/> it is every interval that
    /// ends at or before the primary. If what remains still fills the limit, the join stops
    /// reading the secondary edge until the primary advances, as it does past
    /// <see cref="MaxLead"/>, and the edge's overflow policy decides what upstream does.
    /// </para>
    /// <para>
    /// A full limit costs match quality, not primaries. Each primary still matches against what
    /// the window holds, and a newer secondary still on the edge is not seen until the primary
    /// passes a retained one. Set the limit above the most secondaries that can match at once:
    /// under <see cref="SyncMatch.Within"/>, the most overlapping intervals plus those within the
    /// lead. <see cref="MaxLead"/>'s warning about a producer that feeds both sides applies here
    /// too.
    /// </para>
    /// </remarks>
    public int? MaxRetained { get; }

    public InputPort<TPrimary> Primary { get; }
    public InputPort<TSecondary> Secondary { get; }

    // A join reads both sides before it emits, so a graph that wired only one of them runs and
    // produces nothing. GraphTopology refuses that before the run starts.
    IEnumerable<IWireableInput> IRequiresEveryInput.RequiredInputs => [Primary, Secondary];

    IPort IHoldsItsSecondary.PrimaryInput => Primary;
    IPort IHoldsItsSecondary.SecondaryInput => Secondary;

    // Without a lead or a count limit the join reads the secondary as fast as it arrives, so it
    // can never be the half of a cycle that stops reading.
    bool IHoldsItsSecondary.StopsReadingSecondary => MaxLead.HasValue || MaxRetained.HasValue;

    // The primary is held for the call. The secondary is held in the window, plus the one the
    // reader holds while the window is full; only a count limit bounds that (ADR-0081).
    FrameHolding IDeclaresHolding.HoldingAt(IPort input) =>
        ReferenceEquals(input, Secondary)
            ? MaxRetained is { } limit
                ? FrameHolding.AtMost(limit + 1)
                : FrameHolding.Unbounded
            : FrameHolding.InFlight;
    public OutputPort<TOut> Output { get; }

    /// <summary>Secondaries currently held by the window. Diagnostics and tests.</summary>
    public int RetainedCount => _retained.Count;

    /// <summary>
    /// Whether the join is holding a secondary it has read but not admitted, because it leads
    /// the primary by more than <see cref="MaxLead"/>, or because the window holds
    /// <see cref="MaxRetained"/> secondaries that can all still match. While this is true the
    /// join is not reading the secondary edge. Diagnostics and tests.
    /// </summary>
    public bool IsSecondaryHeld => _retained.HasRoomWaiter;

    public SyncJoinNode(
        string id,
        SyncJoinOperator<TPrimary, TSecondary, TOut> body,
        SyncJoinKeys<TPrimary, TSecondary> keys,
        SyncMatch matchPolicy,
        TimeSpan window,
        TimeSpan? maxStaleness = null,
        FailureResponse onError = FailureResponse.Propagate,
        TimeSpan? maxLead = null,
        int? maxRetained = null
    )
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentOutOfRangeException.ThrowIfLessThan(window, TimeSpan.Zero);
        if (maxLead is { } lead)
            ArgumentOutOfRangeException.ThrowIfLessThan(lead, TimeSpan.Zero, nameof(maxLead));
        if (maxRetained is { } limit)
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, nameof(maxRetained));

        // ADR-0080 decision 8: a retained frame pins its storage, and without a lead the join
        // keeps every secondary that arrives ahead of the primary (#90).
        if (maxLead is null && typeof(IFrame).IsAssignableFrom(typeof(TSecondary)))
        {
            throw new ArgumentException(
                $"Join '{id}' has a frame secondary ({typeof(TSecondary).Name}) and no lead bound. "
                    + "Without one it keeps every secondary that arrives ahead of the primary, and "
                    + "each keeps its frame's storage alive. Set maxLead above the furthest the "
                    + "secondary can run ahead.",
                nameof(maxLead)
            );
        }

        Id = id;
        Body = body;
        Keys = keys;
        MatchPolicy = matchPolicy;
        Window = window;
        MaxStaleness = maxStaleness ?? TimeSpan.MaxValue;
        MaxLead = maxLead;
        MaxRetained = maxRetained;
        OnError = onError;
        Primary = new InputPort<TPrimary>(this, "primary");
        Secondary = new InputPort<TSecondary>(this, "secondary");
        Output = new OutputPort<TOut>(this, "output");
    }

    /// <summary>
    /// Refuses a frame that reaches a join with no lead bound through a secondary type broader
    /// than the frame's own, which the constructor's type check cannot see (ADR-0080, decision 8).
    /// Called on each secondary before it is admitted.
    /// </summary>
    internal void ThrowIfFrameWithoutLead(TSecondary item)
    {
        if (MaxLead is null && item is IFrame)
        {
            throw new InvalidOperationException(
                $"Join '{Id}' received a frame secondary ({item.GetType().Name}) and has no lead "
                    + "bound, so it would keep every frame that arrives ahead of the primary. "
                    + "Set maxLead, or declare the secondary as the frame type so the constructor "
                    + "checks it."
            );
        }
    }

    internal SecondaryWindow<TSecondary> Retained => _retained;

    Task IPumpableNode.RunPumpAsync(GraphRun run) =>
        NodePumps.PumpSyncJoinAsync(this, run);
}

/// <summary>
/// Ordered, evicting store of retained secondary items. Generalises
/// <c>FrameFlow.Whisper.CaptionTimeline</c>'s eviction into the substrate.
/// </summary>
/// <remarks>
/// The window owns one ref per retained entry and disposes it on eviction or
/// <see cref="Clear"/>. <see cref="AdvanceAndMatch"/> hands back a *fresh* ref
/// for the caller to dispose.
/// </remarks>
internal sealed class SecondaryWindow<T>
    where T : class, IRefCounted
{
    private readonly record struct Entry(TimeSpan From, TimeSpan To, T Item);

    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    private TimeSpan _highWater = TimeSpan.MinValue;

    // Whether a primary has been matched since the last Clear. Kept apart from
    // _highWater, whose TimeSpan.MinValue floor is also a legal primary time.
    private bool _primarySeen;

    // Where each timeline the primary left by going back in time had its window begin, nearest on
    // top: a backward step of a primary that names no timeline, or a break to a new named timeline
    // that lands behind where the old window began (ADR-0084). Until the primary climbs back to the
    // top one, a secondary ahead of the primary that ends at or past it belongs to a timeline from
    // before the break. A later break pushes a lower boundary, so the stack ascends from the top.
    private readonly Stack<TimeSpan> _staleFrom = new();

    // Set while the secondary reader is parked on the lead bound or the count limit. Completed
    // and cleared by anything that can make room: the primary advancing, or the window being
    // cleared.
    private TaskCompletionSource? _roomWaiter;

    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    public bool HasRoomWaiter
    {
        get
        {
            lock (_gate)
                return _roomWaiter is not null;
        }
    }

    /// <summary>
    /// Takes ownership of <paramref name="item"/> and files it by
    /// <paramref name="from"/>, unless <paramref name="maxLead"/> is set and the
    /// item leads by more than it, or <paramref name="maxRetained"/> is set and
    /// the window holds that many entries that can still match. At the count
    /// limit, entries that can no longer match are released first. Entries
    /// usually arrive in order, so the insertion point is found by scanning back
    /// from the end. An item that ends more than <paramref name="window"/> behind
    /// the primary, which the next primary would evict, is released at once, and
    /// so is an item from a timeline before a break that took the primary back
    /// (<see cref="SyncJoinNode{TPrimary, TSecondary, TOut}.Window"/>).
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the item was admitted. Otherwise the item is
    /// still the caller's, and the task completes when room may have opened; the
    /// caller tries again then.
    /// </returns>
    public Task? TryAdmit(
        T item,
        TimeSpan from,
        TimeSpan to,
        TimeSpan window,
        TimeSpan? maxLead,
        int? maxRetained,
        SyncMatch policy,
        TimeSpan maxStaleness
    )
    {
        T? toDispose = null;
        List<T>? evicted = null;
        Task? wait;
        lock (_gate)
        {
            // Released rather than filed, a late item cannot outlive the timeline it arrived on
            // and survive a break that went back as if it were on the new timeline.
            if (
                (TryGetCutoff(window, out var cutoff) && to < cutoff)
                || (_staleFrom.TryPeek(out var staleFrom) && to >= staleFrom && from > _highWater)
            )
            {
                toDispose = item;
                wait = null;
            }
            else if (maxLead is { } lead && !HasRoom(from, lead))
            {
                _roomWaiter ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                wait = _roomWaiter.Task;
            }
            else if (maxRetained is { } limit && !HasCountRoom(limit, policy, maxStaleness, out evicted))
            {
                _roomWaiter ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                wait = _roomWaiter.Task;
            }
            else
            {
                int i = _entries.Count;
                while (i > 0 && _entries[i - 1].From > from)
                    i--;
                _entries.Insert(i, new Entry(from, to, item));
                wait = null;
            }
        }
        DisposeAll(evicted);
        toDispose?.Dispose();
        return wait;
    }

    /// <summary>
    /// Advances the high-water mark to <paramref name="t"/>, evicts entries
    /// that have aged out of <paramref name="window"/>, and returns an AddRef'd
    /// match for <paramref name="t"/> under <paramref name="policy"/>, or
    /// <see langword="null"/>. A primary on a new timeline
    /// (<paramref name="step"/>) starts a new timeline in the window first, and
    /// so does an untracked one more than <paramref name="window"/> behind the
    /// high-water mark (<see cref="SyncJoinNode{TPrimary, TSecondary, TOut}.Window"/>).
    /// </summary>
    public T? AdvanceAndMatch(
        TimeSpan t,
        SyncMatch policy,
        TimeSpan window,
        TimeSpan maxStaleness,
        TimelineStep step = TimelineStep.Untracked
    )
    {
        List<T>? evicted = null;
        T? match = null;
        lock (_gate)
        {
            if (step == TimelineStep.NewTimeline)
            {
                StartTimeline(t, window, ref evicted);
            }
            else if (!_primarySeen || t > _highWater)
            {
                _primarySeen = true;
                if (t > _highWater)
                    _highWater = t;
                ReleaseRoomWaiter();
            }
            else if (
                step == TimelineStep.Untracked
                && TryGetCutoff(window, out var oldCutoff)
                && t < oldCutoff
            )
            {
                // Only a primary that names no timeline is judged by its time (ADR-0084). On a
                // timeline it continues, its time does not go back across a break.
                StartTimeline(t, window, ref evicted);
            }

            while (_staleFrom.TryPeek(out var staleFrom) && _highWater >= staleFrom)
                _staleFrom.Pop();

            Evict(window, ref evicted);

            // Entries ascend by From, so the last hit scanning backwards is the
            // newest qualifying one.
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var e = _entries[i];
                if (e.From > t)
                    continue;

                bool hit = policy switch
                {
                    // Half-open so a zero-width interval never matches.
                    SyncMatch.Within => t < e.To,
                    SyncMatch.MostRecentAtOrBefore =>
                        SecondaryCandidates.IsFresh(t, e.From, maxStaleness),
                    _ => throw new ArgumentOutOfRangeException(nameof(policy), policy, null),
                };

                if (hit)
                {
                    // AddRef returns the same instance (ADR-0080, decision 1).
                    e.Item.AddRef();
                    match = e.Item;
                    break;
                }

                // Within: an earlier entry may still cover t, so keep scanning.
                // MostRecentAtOrBefore: everything earlier is staler still.
                if (policy == SyncMatch.MostRecentAtOrBefore)
                    break;
            }
        }
        DisposeAll(evicted);
        return match;
    }

    /// <summary>Disposes and drops every retained entry.</summary>
    public void Clear()
    {
        List<T>? evicted = null;
        lock (_gate)
        {
            CollectAndClear(ref evicted);
            _highWater = TimeSpan.MinValue;
            _primarySeen = false;
            _staleFrom.Clear();
            ReleaseRoomWaiter();
        }
        DisposeAll(evicted);
    }

    /// <summary>
    /// Disposes and drops every retained entry, and keeps the primary's place. For a secondary
    /// on a new timeline: what the window holds is from the secondary's timeline before it.
    /// </summary>
    public void ReleaseEntries()
    {
        List<T>? evicted = null;
        lock (_gate)
        {
            CollectAndClear(ref evicted);
        }
        DisposeAll(evicted);
    }

    // Caller holds _gate.
    private void CollectAndClear(ref List<T>? evicted)
    {
        if (_entries.Count == 0)
            return;
        evicted ??= new List<T>(_entries.Count);
        for (int i = 0; i < _entries.Count; i++)
            evicted.Add(_entries[i].Item);
        _entries.Clear();
    }

    private static void DisposeAll(List<T>? evicted)
    {
        if (evicted is null)
            return;
        for (int i = 0; i < evicted.Count; i++)
            evicted[i].Dispose();
    }

    // Caller holds _gate. The primary is on a new timeline at t: it named a new one, or it named
    // none and stepped back past the window. Every retained entry was kept to match the timeline
    // it left, so every one is released, and the high-water mark moves to t. If t is behind where
    // the old timeline's window began, that point is kept until the primary climbs back to it, so
    // TryAdmit releases a secondary from before the break still on the edge rather than holding
    // it on the lead. A reader held on the lead or the count is released to try again.
    private void StartTimeline(TimeSpan t, TimeSpan window, ref List<T>? evicted)
    {
        CollectAndClear(ref evicted);

        if (_primarySeen && TryGetCutoff(window, out var oldCutoff) && t < oldCutoff)
            _staleFrom.Push(oldCutoff);

        _highWater = t;
        _primarySeen = true;
        ReleaseRoomWaiter();
    }

    // Caller holds _gate. Where the window begins: an entry that ends before it is evicted. There
    // is none before the first primary, and none while the high-water mark is within the window
    // of TimeSpan.MinValue, where subtracting the window would overflow.
    private bool TryGetCutoff(TimeSpan window, out TimeSpan cutoff)
    {
        if (_highWater == TimeSpan.MinValue || _highWater < TimeSpan.MinValue + window)
        {
            cutoff = default;
            return false;
        }

        cutoff = _highWater - window;
        return true;
    }

    // Caller holds _gate. The lead is measured from the primary once one has been
    // seen. Before that it is measured from the earliest retained entry, so a
    // primary gated from the start bounds the window too. An empty window always
    // has room.
    private bool HasRoom(TimeSpan from, TimeSpan lead)
    {
        TimeSpan reference;
        if (_primarySeen)
            reference = _highWater;
        else if (_entries.Count > 0)
            reference = _entries[0].From;
        else
            return true;

        // reference + lead overflows near TimeSpan.MaxValue, and nothing can lead
        // that far anyway.
        return reference > TimeSpan.MaxValue - lead || from <= reference + lead;
    }

    // Caller holds _gate. At the count limit, releases the entries no primary at or after the
    // high-water mark can match, then says whether one more fits. Before any primary every entry
    // is a candidate.
    private bool HasCountRoom(
        int limit,
        SyncMatch policy,
        TimeSpan maxStaleness,
        out List<T>? evicted
    )
    {
        evicted = null;
        int count = _entries.Count;
        if (count < limit)
            return true;
        if (!_primarySeen)
            return false;

        // Zero-allocation mask check via stackalloc for small windows.
        Span<bool> mask = count <= 128 ? stackalloc bool[count] : new bool[count];
        mask.Clear();
        int newest = -1;
        switch (policy)
        {
            case SyncMatch.Within:
                for (int i = 0; i < count; i++)
                    mask[i] = _entries[i].To > _highWater;
                break;

            case SyncMatch.MostRecentAtOrBefore:
                for (int i = 0; i < count; i++)
                {
                    if (_entries[i].From > _highWater)
                        mask[i] = true;
                    else
                        newest = i;
                }
                if (newest >= 0)
                    mask[newest] = SecondaryCandidates.IsFresh(_highWater, _entries[newest].From, maxStaleness);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(policy), policy, null);
        }

        int keep = 0;
        for (int i = 0; i < count; i++)
        {
            if (!mask[i])
            {
                evicted ??= new List<T>();
                evicted.Add(_entries[i].Item);
                continue;
            }
            _entries[keep++] = _entries[i];
        }
        if (keep < count)
            _entries.RemoveRange(keep, count - keep);
        return _entries.Count < limit;
    }

    // Caller holds _gate.
    private void ReleaseRoomWaiter()
    {
        _roomWaiter?.TrySetResult();
        _roomWaiter = null;
    }

    // Caller holds _gate.
    private void Evict(TimeSpan window, ref List<T>? evicted)
    {
        if (!TryGetCutoff(window, out var cutoff))
            return;

        // Scan the whole list rather than stopping at the first survivor.
        // Entries are ordered by From, not by To, so one long or open-ended
        // interval admitted early otherwise shields every later entry whose To
        // has aged out — under Within a long span would pin per-second cues
        // behind it for its whole duration, and under MostRecentAtOrBefore a
        // shielded entry stays matchable past Window, making this property's
        // documented meaning false. The list is window-bounded, so one pass
        // and a single compaction is cheap.
        int keep = 0;
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e.To < cutoff)
            {
                evicted ??= new List<T>();
                evicted.Add(e.Item);
                continue;
            }
            _entries[keep++] = e;
        }
        if (keep < _entries.Count)
            _entries.RemoveRange(keep, _entries.Count - keep);
    }
}

/// <summary>
/// Which retained secondaries can still match (ADR-0081, decision 1). Between window resets, the
/// backward steps of a primary that names no timeline, and the breaks of one that does, the
/// primary's time does not go backwards, so an entry that cannot match the primary now never will.
/// For a named timeline that rests on ADR-0084's promise that presentation times within one
/// timeline are continuous: the window does not judge such a primary by its time.
/// </summary>
internal static class SecondaryCandidates
{
    /// <summary>
    /// Overflow-safe check for whether <paramref name="primary"/> - <paramref name="from"/> is
    /// at most <paramref name="maxStaleness"/> (assuming <paramref name="from"/> &lt;= <paramref name="primary"/>).
    /// </summary>
    public static bool IsFresh(TimeSpan primary, TimeSpan from, TimeSpan maxStaleness) =>
        maxStaleness == TimeSpan.MaxValue
        || (Int128)primary.Ticks - from.Ticks <= maxStaleness.Ticks;

    /// <summary>
    /// For each entry of <paramref name="entries"/>, ordered by <c>From</c>, whether it can match
    /// a primary at <paramref name="primary"/> or later under <paramref name="policy"/>.
    /// </summary>
    public static bool[] Mask(
        IReadOnlyList<(TimeSpan From, TimeSpan To)> entries,
        TimeSpan primary,
        SyncMatch policy,
        TimeSpan maxStaleness
    )
    {
        ArgumentNullException.ThrowIfNull(entries);
        var mask = new bool[entries.Count];
        WriteMask(entries, primary, policy, maxStaleness, mask);
        return mask;
    }

    public static void WriteMask(
        IReadOnlyList<(TimeSpan From, TimeSpan To)> entries,
        TimeSpan primary,
        SyncMatch policy,
        TimeSpan maxStaleness,
        Span<bool> mask
    )
    {
        mask[..entries.Count].Clear();
        switch (policy)
        {
            case SyncMatch.Within:
                for (int i = 0; i < entries.Count; i++)
                    mask[i] = entries[i].To > primary;
                break;

            case SyncMatch.MostRecentAtOrBefore:
                int newest = -1;
                for (int i = 0; i < entries.Count; i++)
                {
                    if (entries[i].From > primary)
                        mask[i] = true;
                    else
                        newest = i;
                }
                if (newest >= 0)
                    mask[newest] = IsFresh(primary, entries[newest].From, maxStaleness);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(policy), policy, null);
        }
    }
}
