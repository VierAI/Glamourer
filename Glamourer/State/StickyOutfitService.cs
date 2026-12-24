// Added by VierAI (2026) for Glamourer (VierAI-fied); see MODIFICATIONS.md.
using System.Text;
using System.Text.Json;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Glamourer.Api.Enums;
using Glamourer.Automation;
using Glamourer.Config;
using Glamourer.Designs;
using Glamourer.Designs.Links;
using Glamourer.Events;
using Glamourer.GameData;
using Glamourer.Interop;
using Glamourer.Services;
using ImSharp;
using Luna;
using Penumbra.GameData.Actors;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Interop;
using Penumbra.GameData.Structs;

namespace Glamourer.State;

/// <summary>
/// Keeps a hidden, per-character "sticky outfit": a snapshot of every part of the local player's state that was set manually
/// (designs applied from the UI, manual edits, advanced dyes and advanced customizations).
/// The snapshot is saved to disk and re-applied whenever the player's draw object is created (zone change, house entry, redraw, login, relog),
/// so that game-side reloads cannot drop manual changes and automation re-application on load cannot override them.
/// Automation is only allowed to win when the automation-relevant state (active set, job, gear set) actually changed.
/// </summary>
public sealed class StickyOutfitService : IDisposable, IRequiredService, ISavable
{
    public const int CurrentVersion = 1;

    /// <summary> After the player's draw object is created, game-side state updates are considered part of loading for this long. </summary>
    private const long LoadWindowMs = 5000;

    /// <summary> The automation-relevant state at the time the sticky outfit was captured. </summary>
    public readonly record struct AutomationKey(string SetName, byte Job, int Gearset, bool GearsetRelevant)
    {
        /// <summary> GearsetRelevant is not stored on disk, so it must not take part in the equality of a loaded and a fresh key. </summary>
        public bool SameAutomation(in AutomationKey other)
            => SetName == other.SetName && Job == other.Job && Gearset == other.Gearset;

        public bool Matches(in AutomationKey current)
        {
            if (SetName != current.SetName || Job != current.Job)
                return false;

            // Only compare gear sets if the current automation set actually has gear set conditions and both values are known.
            if (!current.GearsetRelevant || Gearset < 0 || current.Gearset < 0)
                return true;

            return Gearset == current.Gearset;
        }
    }

    /// <param name="FixedCustomize"> Legacy (1.7.1.310-313): customize values automation held at capture time. No longer written by a capture;
    /// these indices are stripped from the design on reapply, so automation alone decides them. </param>
    public sealed record Entry(DesignBase Design, AutomationKey Key, CustomizeFlag FixedCustomize = 0);

    private readonly Configuration      _config;
    private readonly SaveService        _saveService;
    private readonly StateManager       _state;
    private readonly AutoDesignApplier  _autoDesignApplier;
    private readonly DesignConverter    _converter;
    private readonly CustomizeService   _customize;
    private readonly ItemManager        _items;
    private readonly ActorObjectManager _objects;
    private readonly StateChanged       _stateChanged;
    private readonly StateFinalized     _stateFinalized;
    private readonly EquippedGearset    _equippedGearset;
    private readonly JobService         _jobs;
    private readonly IFramework         _framework;
    private readonly IClientState       _clientState;

    private readonly Dictionary<string, Entry> _entries = [];
    private readonly object                    _sync    = new();

    // Sticky runs on the framework thread; these flags are volatile (and the load window uses Interlocked) because IPC callers
    // may raise state events from other threads.
    private volatile bool _dirty;
    private volatile bool _applying;
    private long          _loadUntil;

    /// <summary> Characters whose stored entry was reapplied (or deliberately edited by the user) in this login session. Cleared on logout. </summary>
    private readonly HashSet<string> _reappliedKeys = [];

    // Post-create watch: bounded by time (inside the load window) and by a write budget, armed only while sticky is active.
    private const long WatchMs          = 3000;
    private const int  WatchMaxWrites   = 3;
    private int        _watchNoChange;
    private long       _lastUserEdit;
    private long       _watchStart;
    private long       _watchUntil;
    private int        _watchWrites;
    private Drift[]?   _pendingVerify;

    /// <summary> Set by a user design apply, revert or advanced dye edit; only then may the stored advanced dyes be dropped. </summary>
    private volatile bool _userMaterialEdit;

    // Set when the user explicitly applied a design or reverted from the UI; forces a capture even inside the load window,
    // with no carry-over from the previous stored entry, so the stored outfit becomes exactly what the user now has.
    private volatile bool _overwriteFromDesign;

    // After a user design apply or revert, MaterialManager may remove stale Manual advanced dyes of changed items on a later
    // prepare call, using the Game source. Within this window those removals trigger a new capture, so the removed dyes do not
    // stay in the stored entry and come back on the next zone or relog.
    private const long MaterialSettleMs = 5000;
    private long       _materialSettleUntil;

    // Sticky file writes are delayed by this much after the last change.
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);

    // The sticky file is only written when something changed (_savePending), and never after the existing file could not be read
    // (_saveBlocked): an unreadable or newer-version file must not be replaced by an empty or partial one.
    private volatile bool _savePending;
    private volatile bool _saveBlocked;

    private readonly record struct Drift(bool IsStain, EquipSlot Slot, CustomizeIndex Index, StainIds WantStain, StainIds HaveStain,
        byte WantValue, byte HaveValue);

    private readonly List<Drift> _drift = [];

    /// <summary> A copy of the stored entries, safe to enumerate from any thread. </summary>
    public IReadOnlyDictionary<string, Entry> Entries
    {
        get
        {
            lock (_sync)
                return new Dictionary<string, Entry>(_entries);
        }
    }

    public StickyOutfitService(Configuration config, SaveService saveService, StateManager state, AutoDesignApplier autoDesignApplier,
        DesignConverter converter, CustomizeService customize, ItemManager items, ActorObjectManager objects, StateChanged stateChanged,
        StateFinalized stateFinalized, EquippedGearset equippedGearset, JobService jobs, IFramework framework, IClientState clientState)
    {
        _config            = config;
        _saveService       = saveService;
        _state             = state;
        _autoDesignApplier = autoDesignApplier;
        _converter         = converter;
        _customize         = customize;
        _items             = items;
        _objects           = objects;
        _stateChanged      = stateChanged;
        _stateFinalized    = stateFinalized;
        _equippedGearset   = equippedGearset;
        _jobs              = jobs;
        _framework         = framework;
        _clientState       = clientState;
        Load();

        _stateChanged.Subscribe(OnStateChanged, StateChanged.Priority.StickyOutfit);
        _stateFinalized.Subscribe(OnStateFinalized, StateFinalized.Priority.StickyOutfit);
        _equippedGearset.Subscribe(OnEquippedGearset, EquippedGearset.Priority.StickyOutfit);
        _jobs.JobChanged   += OnJobChanged;
        _framework.Update  += OnFramework;
        _clientState.Logout += OnLogout;
        RefreshDiagnostics();
    }

    public void Dispose()
    {
        _stateChanged.Unsubscribe(OnStateChanged);
        _stateFinalized.Unsubscribe(OnStateFinalized);
        _equippedGearset.Unsubscribe(OnEquippedGearset);
        _jobs.JobChanged   -= OnJobChanged;
        _framework.Update  -= OnFramework;
        _clientState.Logout -= OnLogout;
        StickyDiag.Enabled = false;

        // Flush a pending user edit and a pending delayed save, so a plugin unload right after an edit does not lose it.
        // Nothing is written if nothing changed, if sticky is off, or if the stored file could not be read on load.
        try
        {
            if (_dirty && Active && !_applying)
                Capture();
            if (_savePending && !_saveBlocked)
                _saveService.ImmediateSaveSync(this);
        }
        catch (Exception ex)
        {
            Glamourer.Log.Error($"[StickyOutfit] Could not save sticky outfits on unload:\n{ex}");
        }
    }

    private void OnLogout(int type, int code)
    {
        // Take a pending user edit along (Capture checks that the player is still valid), then drop all per-session state.
        if (_dirty && Active)
            Capture();
        _dirty = false;
        Interlocked.Exchange(ref _loadUntil, 0);
        lock (_sync)
            _reappliedKeys.Clear();
        _watchUntil       = 0;
        _pendingVerify    = null;
        _userMaterialEdit    = false;
        _overwriteFromDesign = false;
        _materialSettleUntil = 0;
    }

    /// <summary> Request a delayed save of the sticky file, unless the stored file could not be read on load. </summary>
    private void QueueSave()
    {
        if (_saveBlocked)
            return;

        _savePending = true;
        _saveService.DelaySave(this, SaveDelay);
    }

    private bool IsReapplied(string key)
    {
        lock (_sync)
            return _reappliedKeys.Contains(key);
    }

    private void MarkReapplied(string key)
    {
        lock (_sync)
            _reappliedKeys.Add(key);
    }

    /// <summary> Sticky outfit is on and not overridden by the revert-on-zone-change setting. </summary>
    public bool Active
        => _config.EnableStickyOutfit && !_config.RevertManualChangesOnZoneChange;

    private void RefreshDiagnostics()
    {
        StickyDiag.Enabled     = Active && _config.StickyDiagnostics;
        StickyDiag.LocalPlayer = StickyDiag.Enabled ? _objects.PlayerData.Identifier : ActorIdentifier.Invalid;
    }

    private bool InLoadWindow
        => Environment.TickCount64 < Interlocked.Read(ref _loadUntil);

    private static string ToKey(in ActorIdentifier identifier)
        => $"{identifier.PlayerName}@{identifier.HomeWorld.Id}";

    private static bool IsLocalPlayer(Actor actor, in ActorIdentifier identifier)
        => identifier.Type is IdentifierType.Player && actor.Valid && actor.Index.Index == 0;

    /// <summary>
    /// Game updates normally overwrite Manual values and only respect Fixed (automation/IPC).
    /// With sticky outfits enabled, the local player's Manual/Pending values must also survive
    /// zone changes, world travel and house entry, including stains on items the game treats as undyeable.
    /// </summary>
    public bool ProtectsFromGame(Actor actor, in ActorIdentifier identifier, StateSource source)
    {
        if (source.IsFixed())
            return true;
        // Only the user's own Manual source: values another plugin wrote once through IPC (IpcManual, IpcPending) are not the user's
        // and keep upstream behaviour, so the game may still overwrite them.
        if (!Active || !IsUserManual(source))
            return false;
        return IsLocalPlayer(actor, identifier);
    }

    /// <summary>
    /// Called from <see cref="StateListener"/> while the local player's draw object is being created,
    /// right after automation has been reduced onto the state, before the state is written into the new draw object.
    /// Only edits the state, the draw object picks it up through the creation hooks.
    /// Returns true only if a stored outfit was actually reapplied onto the state.
    /// </summary>
    public bool OnCharacterCreating(Actor actor, in ActorIdentifier identifier, ActorState state)
    {
        if (!Active || !IsLocalPlayer(actor, identifier))
            return false;

        StickyDiag.Mark("OnCharacterCreating");

        // Make sure any change made just before the reload is part of the snapshot.
        // This must not be skipped inside the load window: every redraw (including the ones caused by the user's own edits)
        // restarts the window, and a second edit made shortly after the first would otherwise be overwritten by the stale snapshot below.
        // Capture() itself skips a capture that would delete a not-yet-reapplied entry.
        var key = ToKey(identifier);
        if (_dirty)
            Capture();

        Interlocked.Exchange(ref _loadUntil, Environment.TickCount64 + LoadWindowMs);

        Entry? entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out entry))
                return false;
        }

        if (state.IsLocked || !state.ModelData.IsHuman || actor.IsTransformed || _objects.IsInGPose)
        {
            // The reapply is skipped: do not let a later capture of the (unapplied) state delete the entry.
            if (!IsReapplied(key))
                _dirty = false;
            return false;
        }

        var current = ComputeAutomationKey(actor, identifier, state);
        if (!entry.Key.Matches(current))
        {
            // Outside of the logged-in world (e.g. lobby models) game data may not be reliable yet, so do not drop anything there.
            if (!_clientState.IsLoggedIn)
                return false;

            // A real automation trigger happened while we were not watching (other device, no plugins, ...): automation wins.
            Glamourer.Log.Information(
                $"[StickyOutfit] Automation state changed since last capture (job {entry.Key.Job}->{current.Job}, gearset {entry.Key.Gearset}->{current.Gearset}, set changed={entry.Key.SetName != current.SetName}), dropping sticky outfit.");
            lock (_sync)
                _entries.Remove(key);
            QueueSave();
            return false;
        }

        _applying = true;
        try
        {
            var before     = state.ModelData.Customize[CustomizeIndex.BustSize];
            var beforeSrc  = state.Sources[CustomizeIndex.BustSize];
            var saved      = entry.Design.DesignData.Customize[CustomizeIndex.BustSize];
            var savedApply = entry.Design.DoApplyCustomize(CustomizeIndex.BustSize);
            var pushed = StickyDiag.Push("sticky reapply");
            try
            {
                // Automation-held customize is never restored by sticky and never promoted to Manual. Automation has just been
                // reduced onto the state: if the current automation still provides the index, it holds it again as Fixed; if the rule
                // was disabled or removed, the cached value is dropped so the game value shows, as it would without sticky.
                var design = entry.Design;
                if (entry.FixedCustomize is not 0)
                {
                    design = new DesignBase(entry.Design);
                    foreach (var index in CustomizeIndex.Values)
                    {
                        var flag = index.ToFlag();
                        if ((entry.FixedCustomize & flag) != 0)
                            design.Application.CustomizeRaw &= ~flag;
                    }
                }

                _state.ApplyDesign(state, new MergedDesign(design),
                    new ApplySettings(Source: StateSource.Manual, RespectManual: true, UseSingleSource: true, SkipActorApply: true));
            }
            finally
            {
                StickyDiag.Pop(pushed);
            }

            MarkReapplied(key);
            var after    = state.ModelData.Customize[CustomizeIndex.BustSize];
            var afterSrc = state.Sources[CustomizeIndex.BustSize];
            var skipped  = savedApply && beforeSrc.IsManual() && before.Value != saved.Value && after.Value == before.Value;
            StickyDiag.Info(
                $"reapply savedBust={saved.Value} apply={savedApply} state {before.Value}->{after.Value} src {beforeSrc}->{afterSrc} respectManualSkip={skipped}");
            Glamourer.Log.Verbose($"[StickyOutfit] Re-applied sticky outfit to {identifier.Incognito(null)}.");
            return true;
        }
        catch (Exception ex)
        {
            Glamourer.Log.Error($"[StickyOutfit] Could not re-apply sticky outfit:\n{ex}");
            return false;
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>
    /// After a NoChange create hook in which <see cref="OnCharacterCreating"/> reapplied a stored outfit, write the restored
    /// sticky values into the create arguments. Always writes ArmorWithState so a design item that differs from the game item is
    /// applied, not just its stain. Slots and customizations the game or another plugin transformed in this hook are left alone.
    /// Must not be used on Transformed/Change or in GPose.
    /// </summary>
    public unsafe void WriteCreateArgs(Actor actor, in ActorIdentifier identifier, ActorState state, ref CustomizeArray customize,
        nint equipData, uint createModelId, EquipFlag transformedSlots, bool customizeTransformed)
    {
        if (!Active || !IsLocalPlayer(actor, identifier))
            return;
        if (state.IsLocked || !state.ModelData.IsHuman || equipData == nint.Zero)
            return;
        if (actor.IsTransformed || _objects.IsInGPose || createModelId != state.ModelData.ModelId)
            return;

        if (StickyDiag.Enabled)
        {
            var actorBust = actor.IsCharacter ? (*actor.Customize)[CustomizeIndex.BustSize].Value : (byte)255;
            var hookBust  = customize[CustomizeIndex.BustSize].Value;
            var stateBust = state.ModelData.Customize[CustomizeIndex.BustSize].Value;
            StickyDiag.Info(
                $"create args actorBust={actorBust} hookBust={hookBust} stateBust={stateBust} src={state.Sources[CustomizeIndex.BustSize]}");
        }

        if (!customizeTransformed)
        {
            StickyDiag.Bust(state, customize[CustomizeIndex.BustSize], state.ModelData.Customize[CustomizeIndex.BustSize],
                state.Sources[CustomizeIndex.BustSize], "create args");
            customize = state.ModelData.Customize;
        }
        var armors = (CharacterArmor*)equipData;
        foreach (var slot in EquipSlotExtensions.EqdpSlots)
        {
            // A slot the game or Penumbra transformed keeps its own model; TryWriteTransformedStain already handled its stain.
            if ((transformedSlots & slot.ToFlag()) != 0)
                continue;

            armors[slot.ToIndex()] = state.ModelData.ArmorWithState(slot);
        }
    }

    /// <summary>
    /// On a Transformed hook (e.g. a Penumbra model redirect), only the local player's manual stain
    /// is written, so a Glamourer dye on an undyeable or redirected item survives without replacing the model.
    /// </summary>
    public bool TryWriteTransformedStain(Actor actor, in ActorIdentifier identifier, ActorState state, EquipSlot slot,
        ref CharacterArmor armor)
    {
        if (!Active || !IsLocalPlayer(actor, identifier) || _objects.IsInGPose)
            return false;
        if (!IsUserManual(state.Sources[slot, true]))
            return false;

        armor = armor.With(state.ModelData.Stain(slot));
        return true;
    }

    private void OnStateChanged(in StateChanged.Arguments arguments)
    {
        if (_applying || !Active)
            return;

        // A plain reapply only writes the current state to the model again; it is not an edit. (Reapply and revert to automation
        // end in their own finalization, handled in OnStateFinalized.)
        if (arguments.Type is StateChangeType.Reapply)
            return;

        // Upstream's Design event carries the wetness source instead of the apply source, so read the real one from the state manager.
        // A Game-sourced event raised inside a user batch (the advanced dye window's "reset to game" buttons) is a user edit, too.
        var batch  = _state.LastBatchSource;
        var source = arguments.Type is StateChangeType.Design || (arguments.Source is StateSource.Game && IsUserManual(batch))
            ? batch
            : arguments.Source;

        // After a user design apply or revert, MaterialManager removes stale Manual advanced dyes of changed items with the Game
        // source. Capture again so those removed dyes leave the stored entry instead of coming back on the next zone or relog.
        if (arguments.Type is StateChangeType.MaterialValue && arguments.Source is StateSource.Game
         && _materialSettleUntil is not 0 && Environment.TickCount64 < _materialSettleUntil
         && arguments.State.Identifier.Type is IdentifierType.Player
         && arguments.State.Identifier.Equals(_objects.PlayerData.Identifier))
        {
            _userMaterialEdit = true;
            _dirty            = true;
            return;
        }

        // Only user edits should update the snapshot. IPC writers (other plugins) use Ipc sources and are never captured. Game updates after a zone,
        // world travel or house entry would otherwise recapture defaults (BustSize 100, undyed stains) over the sticky outfit.
        // A user edit always wins, also inside the load window: sticky's own reapply runs with _applying set and never gets here.
        if (!IsUserManual(source))
            return;

        if (arguments.State.Identifier.Type is not IdentifierType.Player || !arguments.State.Identifier.Equals(_objects.PlayerData.Identifier))
            return;

        // A user design apply, revert or advanced dye edit may drop the stored advanced dyes.
        if (arguments.Type is StateChangeType.Design or StateChangeType.MaterialValue or StateChangeType.Reset)
            _userMaterialEdit = true;

        // A user design apply or revert replaces the stored outfit completely (see _overwriteFromDesign).
        if (arguments.Type is StateChangeType.Design or StateChangeType.Reset)
        {
            _overwriteFromDesign = true;
            _materialSettleUntil = Environment.TickCount64 + MaterialSettleMs;
        }

        MarkReapplied(ToKey(arguments.State.Identifier));
        _lastUserEdit = Environment.TickCount64;
        _dirty = true;
    }

    private void OnStateFinalized(in StateFinalized.Arguments arguments)
    {
        if (_applying || !Active)
            return;

        // Gearset and model-change finalization are game- or automation-driven and must not recapture over sticky.
        if (arguments.Type is StateFinalizationType.Gearset or StateFinalizationType.ModelChange)
            return;

        // Only batches the user started (UI, commands) trigger a capture; IPC, automation and game batches do not.
        if (!IsUserManual(_state.LastBatchSource))
            return;

        if (!arguments.Actors.Objects.Any(a => a.Valid && a.Index.Index == 0))
            return;

        // A plain reapply only writes the current state to the model again; it is not an edit, and marking the character as
        // reapplied here (e.g. right after a plugin reload) would let the next capture delete a not-yet-reapplied entry.
        if (arguments.Type is StateFinalizationType.Reapply)
            return;

        // Every other user batch replaces what the user had: a full or partial revert, a revert to or reapply of automation, or a design
        // apply. Some of them (equipment or customize only resets, revert to automation) fire no user-sourced StateChanged event,
        // so the stored advanced dyes may be dropped from here, too; otherwise old advanced dyes would come back on the next load.
        _userMaterialEdit = true;

        // User reverts and design applies replace the stored outfit completely, including the ones that fire no user-sourced
        // StateChanged event (equipment or customize only resets, revert to automation).
        if (arguments.Type is StateFinalizationType.DesignApplied or StateFinalizationType.Revert or StateFinalizationType.RevertAdvanced
            or StateFinalizationType.RevertCustomize or StateFinalizationType.RevertEquipment or StateFinalizationType.RevertAutomation)
        {
            _overwriteFromDesign = true;
            _materialSettleUntil = Environment.TickCount64 + MaterialSettleMs;
        }

        var (identifier, _) = _objects.PlayerData;
        if (identifier.IsValid)
            MarkReapplied(ToKey(identifier));
        _dirty = true;
    }

    private void OnEquippedGearset(in EquippedGearset.Arguments arguments)
    {
        // Re-clicking the gear set that is already equipped changes nothing for the stored outfit.
        if (Active && !_applying && arguments.Id != arguments.PriorId)
            _dirty = true;
    }

    private void OnJobChanged(Actor actor, Job oldJob, Job newJob)
    {
        if (Active && !_applying && actor.Valid && actor.Index.Index == 0)
            _dirty = true;
    }

    /// <summary>
    /// After the local player's draw object is created, watch the model for a few seconds. The game can rewrite values after load
    /// without a redraw (the scale-based bust size, and dyes on slots it cannot dye, such as rings). Any value the state holds from a user or
    /// automation source that the model lost is written back through the non-redraw paths. Only armed while sticky is active and not in GPose;
    /// bounded by time (inside the load window) and by a write budget.
    /// </summary>
    public void WatchPostCreate()
    {
        if (!Active || _objects.IsInGPose)
            return;

        var now = Environment.TickCount64;
        _watchStart  = now;
        _watchUntil  = now + WatchMs;
        _watchWrites = WatchMaxWrites;
        _watchNoChange = 0;
        _pendingVerify = null;
    }

    private void OnFramework(IFramework _)
    {
        RefreshDiagnostics();
        StickyDiag.Tick();
        PollPostCreate();
        if (!_dirty || (InLoadWindow && !_overwriteFromDesign) || !Active)
            return;

        Capture();
    }

    /// <summary> Automation (Fixed) and user values; values owned by other plugins (Ipc sources) are left to those plugins. </summary>
    private static bool ProtectedSource(StateSource source)
        => source is StateSource.Fixed || IsUserManual(source);

    /// <summary> Collect every value that state holds from a protected source but the model currently does not show. </summary>
    private void CollectDrift(Actor actor, ActorState state, out CustomizeFlag customizeMask)
    {
        _drift.Clear();
        customizeMask = 0;
        var model = actor.Model;

        foreach (var slot in EquipSlotExtensions.EqdpSlots)
        {
            if (slot is EquipSlot.Head && !state.ModelData.IsHatVisible())
                continue;
            if (!ProtectedSource(state.Sources[slot, true]))
                continue;

            var armor = model.GetArmor(slot);
            if (armor.Set.Id is 0)
                continue;

            var want = state.ModelData.Stain(slot);
            if (armor.Stains != want)
                _drift.Add(new Drift(true, slot, default, want, armor.Stains, 0, 0));
        }

        var desired = state.ModelData.Customize;
        var current = model.GetCustomize();
        var flags   = CustomizeArray.Compare(current, desired);
        if (flags == 0 || flags.RequiresRedraw())
            return;

        foreach (var index in CustomizeIndex.Values)
        {
            var flag = index.ToFlag();
            if ((flags & flag) == 0 || !ProtectedSource(state.Sources[index]))
                continue;

            customizeMask |= flag;
            _drift.Add(new Drift(false, default, index, default, default, desired[index].Value, current[index].Value));
        }
    }

    private void PollPostCreate()
    {
        if (_watchUntil is 0)
            return;

        var now = Environment.TickCount64;
        // An expired watch still gets one more pass if the last write is waiting for its one-frame verification.
        var expired = now > _watchUntil || _watchWrites <= 0;
        if (!Active || _objects.IsInGPose || expired && _pendingVerify is null)
        {
            _watchUntil    = 0;
            _pendingVerify = null;
            return;
        }

        var (identifier, data) = _objects.PlayerData;
        if (!identifier.IsValid || identifier.Type is not IdentifierType.Player || !data.Valid
         || !_state.TryGetValue(identifier, out var state) || !state.ModelData.IsHuman || state.IsLocked)
        {
            StopIfExpired(expired);
            return;
        }

        var actor = data.Objects[0];
        if (!actor.Valid || actor.Index.Index != 0 || !actor.IsCharacter || !actor.Model.IsHuman || actor.IsTransformed)
        {
            StopIfExpired(expired);
            return;
        }

        CollectDrift(actor, state, out var mask);

        // A write that changed nothing in its own frame may land one frame later: log it as a correction then.
        if (_pendingVerify is { } pending)
        {
            _pendingVerify = null;
            var deferred = Corrected(pending);
            if (deferred.Count > 0)
            {
                _watchNoChange = 0;
                LogCorrection(deferred, now - _watchStart, true);
            }
        }

        if (expired)
        {
            _watchUntil = 0;
            return;
        }

        if (_drift.Count is 0)
            return;

        var before = _drift.ToArray();
        _watchWrites--;
        var pushed = StickyDiag.Push("post-create watch");
        try
        {
            foreach (var d in before)
            {
                if (d.IsStain)
                    _state.WriteStainOnly(actor, d.Slot, d.WantStain);
            }

            if (mask != 0)
                _state.WriteCustomizeOnly(actor, state, mask);
        }
        finally
        {
            StickyDiag.Pop(pushed);
        }

        // Re-check what is still drifting; whatever is gone was corrected by this write.
        CollectDrift(actor, state, out _);
        var corrected = Corrected(before);
        if (corrected.Count > 0)
        {
            _watchNoChange = 0;
            LogCorrection(corrected, now - _watchStart, false);
        }
        else if (++_watchNoChange < 2)
        {
            _pendingVerify = before;
        }
        else
        {
            // Two consecutive writes changed nothing (a deferred slot update gets one frame of grace): do not fight the game any further.
            StickyDiag.Info($"watch wrote {before.Length} drifted value(s) twice but nothing changed, stopping");
            _watchUntil = 0;
        }
    }

    private void StopIfExpired(bool expired)
    {
        if (!expired)
            return;

        _watchUntil    = 0;
        _pendingVerify = null;
    }

    /// <summary> The values of <paramref name="before"/> that are no longer in the current drift list. </summary>
    private List<Drift> Corrected(Drift[] before)
    {
        var corrected = new List<Drift>(before.Length);
        foreach (var d in before)
        {
            var stillDrifting = false;
            foreach (var r in _drift)
            {
                if (r.IsStain == d.IsStain && (d.IsStain ? r.Slot == d.Slot : r.Index == d.Index))
                {
                    stillDrifting = true;
                    break;
                }
            }

            if (!stillDrifting)
                corrected.Add(d);
        }

        return corrected;
    }

    /// <summary> One concise line each time the watch really put a value back. Slots and customize indices only, no names. </summary>
    private static void LogCorrection(List<Drift> corrected, long elapsedMs, bool deferred)
    {
        var sb = new StringBuilder();
        foreach (var d in corrected)
        {
            if (sb.Length > 0)
                sb.Append(", ");
            if (d.IsStain)
                sb.Append($"{d.Slot} stain {d.HaveStain.Stain1.Id}/{d.HaveStain.Stain2.Id}->{d.WantStain.Stain1.Id}/{d.WantStain.Stain2.Id}");
            else
                sb.Append($"{d.Index} {d.HaveValue}->{d.WantValue}");
        }

        Glamourer.Log.Information($"[StickyOutfit] post-load watch corrected {sb} (t+{elapsedMs}ms{(deferred ? ", deferred" : string.Empty)})");
    }

    /// <summary> Snapshot the manual layer of the local player's state. </summary>
    private void Capture()
    {
        // Leave _dirty set while in GPose so a GPose-only edit is captured once GPose ends.
        if (_objects.IsInGPose)
            return;

        _dirty = false;

        var (identifier, data) = _objects.PlayerData;
        if (!identifier.IsValid || identifier.Type is not IdentifierType.Player || !data.Valid)
            return;

        if (!_state.TryGetValue(identifier, out var state) || !state.ModelData.IsHuman)
            return;

        var actor = data.Objects[0];
        var key   = ToKey(identifier);
        Entry? previous;
        lock (_sync)
            _entries.TryGetValue(key, out previous);

        // Until this character's entry was reapplied (or the user edited something) in this session, a state without manual sources
        // (first create after login, plugin reload, a locked state) must not delete or strip the stored entry. After that, it is a real revert.
        var overwrite = _overwriteFromDesign;
        _overwriteFromDesign = false;

        // A user design apply or revert is an edit, so it is never skipped here.
        if (!overwrite && previous is not null && !IsReapplied(key) && !HasUserManual(state))
        {
            StickyDiag.Info($"skipped pre-reapply capture (entry not yet reapplied this session, no manual sources)");
            return;
        }

        bool any;
        var design = overwrite
            ? CreateManualDesign(state, null, 0, out any)
            : CreateManualDesign(state, previous?.Design, previous?.FixedCustomize ?? 0, out any);
        _userMaterialEdit = false;
        if (!any)
        {
            lock (_sync)
            {
                if (_entries.Remove(key))
                {
                    StickyDiag.Info($"capture cleared (no manual sources)");
                    QueueSave();
                }
            }
            return;
        }

        var automationKey = ComputeAutomationKey(actor, identifier, state);
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var old) && old.Key.SameAutomation(automationKey) && old.FixedCustomize == 0
             && SameDesign(old.Design, design))
                return;

            if (StickyDiag.Enabled)
            {
                if (old is not null)
                    LogEquipStainChanges(old.Design, design);
                LogCaptureDiff(old?.Design, design, state);
            }
            _entries[key] = new Entry(design, automationKey);
        }
        QueueSave();
    }

    private static bool SameDesign(DesignBase lhs, DesignBase rhs)
    {
        static byte[] Bytes(DesignBase design)
        {
            using var stream = new MemoryStream();
            using (var j = new Utf8JsonWriter(stream))
                design.Serialize(j);
            return stream.ToArray();
        }

        return Bytes(lhs).AsSpan().SequenceEqual(Bytes(rhs));
    }

    private static bool IsUserManual(StateSource source)
        => source is StateSource.Manual or StateSource.Pending;

    /// <summary>
    /// Create a temporary design that applies exactly the manually set parts of the state.
    /// Values another plugin currently holds through IPC are not the user's, but they also must not strip the stored outfit:
    /// for those, the previously stored value (if any) is kept, so the outfit comes back once the plugin lets go.
    /// </summary>
    private DesignBase CreateManualDesign(ActorState state, DesignBase? old, CustomizeFlag legacyFixedCustomize, out bool any)
    {
        EquipFlag              equip      = 0;
        BonusItemFlag          bonus      = 0;
        CustomizeFlag          customize  = 0;
        CrestFlag              crest      = 0;
        CustomizeParameterFlag parameters = 0;
        MetaFlag               meta       = 0;

        EquipFlag              keepEquip     = 0;
        BonusItemFlag          keepBonus     = 0;
        CustomizeFlag          keepCustomize = 0;
        CrestFlag              keepCrest     = 0;
        CustomizeParameterFlag keepParams    = 0;
        MetaFlag               keepMeta      = 0;

        foreach (var slot in EquipSlotExtensions.FullSlots)
        {
            var item = state.Sources[slot, false];
            if (IsUserManual(item))
                equip |= slot.ToFlag();
            else if (item.IsIpc() && old is not null && old.DoApplyEquip(slot))
                keepEquip |= slot.ToFlag();

            var stain = state.Sources[slot, true];
            if (IsUserManual(stain))
                equip |= slot.ToStainFlag();
            else if (stain.IsIpc() && old is not null && old.DoApplyStain(slot))
                keepEquip |= slot.ToStainFlag();
        }

        foreach (var slot in BonusExtensions.AllFlags)
        {
            var source = state.Sources[slot];
            if (IsUserManual(source))
                bonus |= slot;
            else if (source.IsIpc() && old is not null && old.DoApplyBonusItem(slot))
                keepBonus |= slot;
        }

        foreach (var index in CustomizeIndex.Values)
        {
            var source = state.Sources[index];
            if (IsUserManual(source))
                customize |= index.ToFlag();
            else if (source.IsIpc() && old is not null && old.DoApplyCustomize(index))
                // A legacy automation-held customize value (FixedCustomize from 310-313) is not a user value; do not keep it.
                keepCustomize |= index.ToFlag() & ~legacyFixedCustomize;
            // Values held by automation (Fixed) are not stored: automation is reduced onto the state before every reapply,
            // so it restores the values it still provides itself, and a disabled or removed rule must not come back from the cache.
        }

        foreach (var slot in CrestExtensions.AllRelevantSet)
        {
            var source = state.Sources[slot];
            if (IsUserManual(source))
                crest |= slot;
            else if (source.IsIpc() && old is not null && old.DoApplyCrest(slot))
                keepCrest |= slot;
        }

        foreach (var flag in CustomizeParameterExtensions.AllFlags)
        {
            var source = state.Sources[flag];
            if (IsUserManual(source))
                parameters |= flag;
            else if (source.IsIpc() && old is not null && old.DoApplyParameter(flag))
                keepParams |= flag;
        }

        foreach (var index in MetaExtensions.AllRelevant)
        {
            // Wetness is not persisted in designs and is temporary anyway.
            if (index is MetaIndex.Wetness)
                continue;

            var source = state.Sources[index];
            if (IsUserManual(source))
                meta |= index.ToFlag();
            else if (source.IsIpc() && old is not null && old.DoApplyMeta(index))
                keepMeta |= index.ToFlag();
        }

        var hasUserMaterials = false;
        foreach (var (_, value) in state.Materials.Values)
        {
            if (IsUserManual(value.Source))
            {
                hasUserMaterials = true;
                break;
            }
        }

        // Advanced dyes of the stored entry may only be dropped by the user (a design apply, revert or advanced dye edit).
        var keepMaterials = !_userMaterialEdit && old is not null && old.Materials.Count > 0;
        var anyKept = keepEquip is not 0 || keepBonus is not 0 || keepCustomize is not 0 || keepCrest is not 0 || keepParams is not 0
         || keepMeta is not 0;
        var anyCore = equip is not 0 || bonus is not 0 || customize is not 0 || crest is not 0 || parameters is not 0 || meta is not 0
         || hasUserMaterials || keepMaterials || anyKept;
        var design = _converter.Convert(state,
            new ApplicationRules(new ApplicationCollection(equip | keepEquip, bonus | keepBonus, customize | keepCustomize,
                crest | keepCrest, parameters | keepParams, meta | keepMeta), false));
        if (anyKept)
        {
            ref var data = ref design.GetDesignDataRef();
            foreach (var slot in EquipSlotExtensions.FullSlots)
            {
                if ((keepEquip & slot.ToFlag()) != 0)
                    data.SetItem(slot, old!.DesignData.Item(slot));
                if ((keepEquip & slot.ToStainFlag()) != 0)
                    data.SetStain(slot, old!.DesignData.Stain(slot));
            }

            foreach (var slot in BonusExtensions.AllFlags)
            {
                if ((keepBonus & slot) != 0)
                    data.SetBonusItem(slot, old!.DesignData.BonusItem(slot));
            }

            foreach (var index in CustomizeIndex.Values)
            {
                if ((keepCustomize & index.ToFlag()) != 0)
                    data.Customize[index] = old!.DesignData.Customize[index];
            }

            foreach (var slot in CrestExtensions.AllRelevantSet)
            {
                if ((keepCrest & slot) != 0)
                    data.SetCrest(slot, old!.DesignData.Crest(slot));
            }

            foreach (var flag in CustomizeParameterExtensions.AllFlags)
            {
                if ((keepParams & flag) != 0)
                    data.Parameters.Set(flag, old!.DesignData.Parameters[flag]);
            }

            foreach (var index in MetaExtensions.AllRelevant)
            {
                if ((keepMeta & index.ToFlag()) != 0)
                    data.SetMeta(index, old!.DesignData.GetMeta(index));
            }

            StickyDiag.Info($"capture kept stored values held by IPC: equip={keepEquip} bonus={keepBonus} customize={keepCustomize} crest={keepCrest} params={keepParams} meta={keepMeta}");
        }

        // Advanced dyes are kept independently of whether the item itself was set manually.
        var materials = design.GetMaterialDataRef();
        foreach (var (key, value) in state.Materials.Values)
        {
            if (IsUserManual(value.Source))
                materials.AddOrUpdateValue(key, value.Convert());
        }

        if (keepMaterials)
        {
            var kept = 0;
            foreach (var (key, value) in old!.Materials)
            {
                if (materials.TryAddValue(key, value))
                    ++kept;
            }

            if (kept > 0)
                StickyDiag.Info($"capture kept {kept} stored advanced dye value(s) removed by a non-user writer");
        }

        any = anyCore || design.Materials.Count > 0;
        return design;
    }

    /// <summary> True if any persisted part of the state is currently a user-manual source. </summary>
    private static bool HasUserManual(ActorState state)
    {
        foreach (var slot in EquipSlotExtensions.FullSlots)
        {
            if (IsUserManual(state.Sources[slot, false]) || IsUserManual(state.Sources[slot, true]))
                return true;
        }

        foreach (var index in CustomizeIndex.Values)
        {
            if (IsUserManual(state.Sources[index]))
                return true;
        }

        foreach (var slot in BonusExtensions.AllFlags)
        {
            if (IsUserManual(state.Sources[slot]))
                return true;
        }

        foreach (var slot in CrestExtensions.AllRelevantSet)
        {
            if (IsUserManual(state.Sources[slot]))
                return true;
        }

        foreach (var flag in CustomizeParameterExtensions.AllFlags)
        {
            if (IsUserManual(state.Sources[flag]))
                return true;
        }

        foreach (var index in MetaExtensions.AllRelevant)
        {
            if (index is not MetaIndex.Wetness && IsUserManual(state.Sources[index]))
                return true;
        }

        foreach (var (_, value) in state.Materials.Values)
        {
            if (IsUserManual(value.Source))
                return true;
        }

        return false;
    }

    /// <summary> Diagnostics only (StickyDiag): a capture changed the stored dye of an equipment slot. Says how long ago the last user edit was. </summary>
    private void LogEquipStainChanges(DesignBase old, DesignBase design)
    {
        StringBuilder? sb = null;
        foreach (var slot in EquipSlotExtensions.EqdpSlots)
        {
            if (!old.DoApplyStain(slot))
                continue;

            var was = old.DesignData.Stain(slot);
            var now = design.DoApplyStain(slot) ? design.DesignData.Stain(slot) : was;
            if (now == was)
                continue;

            sb ??= new StringBuilder();
            if (sb.Length > 0)
                sb.Append(", ");
            sb.Append($"{slot} {was.Stain1.Id}/{was.Stain2.Id}->{now.Stain1.Id}/{now.Stain2.Id}");
        }

        if (sb is null)
            return;

        var ago = _lastUserEdit is 0 ? -1 : Environment.TickCount64 - _lastUserEdit;
        Glamourer.Log.Information($"[StickyOutfit] capture changed stored dye {sb} (last user edit {(ago < 0 ? "never this session" : $"{ago}ms ago")})");
    }

    private static void LogCaptureDiff(DesignBase? old, DesignBase design, ActorState state)
    {
        var sb = new StringBuilder();
        foreach (var index in CustomizeIndex.Values)
        {
            var nowApply = design.DoApplyCustomize(index);
            var wasApply = old?.DoApplyCustomize(index) ?? false;
            var now      = design.DesignData.Customize[index];
            var was      = old is not null ? old.DesignData.Customize[index] : default;
            if (nowApply == wasApply && (!nowApply || now.Value == was.Value))
                continue;

            if (sb.Length > 0)
                sb.Append(", ");
            if (!wasApply && nowApply)
                sb.Append($"{index} +{now.Value} ({state.Sources[index]})");
            else if (wasApply && !nowApply)
                sb.Append($"{index} dropped ({was.Value})");
            else
                sb.Append($"{index} {was.Value}->{now.Value} ({state.Sources[index]})");
        }

        var bust    = design.DesignData.Customize[CustomizeIndex.BustSize];
        var bustSrc = state.Sources[CustomizeIndex.BustSize];
        if (sb.Length == 0)
        {
            StickyDiag.Info(
                $"capture updated (no customize diff) BustSize={bust.Value} apply={design.DoApplyCustomize(CustomizeIndex.BustSize)} src={bustSrc}");
            return;
        }

        StickyDiag.Info($"capture customize {sb} | BustSize={bust.Value} apply={design.DoApplyCustomize(CustomizeIndex.BustSize)} src={bustSrc}");
    }

    private unsafe AutomationKey ComputeAutomationKey(Actor actor, in ActorIdentifier identifier, ActorState state)
    {
        var job = actor.IsCharacter ? actor.Job : state.LastJob.Id;
        var gearset = -1;
        var module  = RaptureGearsetModule.Instance();
        if (module is not null)
            gearset = module->CurrentGearsetIndex;

        if (!_autoDesignApplier.TryGetPlayerSet(identifier, out var set))
            return new AutomationKey(string.Empty, job, gearset, false);

        var gearsetRelevant = set.Designs.Any(d => d.Conditions.GearsetIndex >= 0);
        return new AutomationKey(set.Name, job, gearset, gearsetRelevant);
    }

    #region Saving

    public string ToFilePath(FilenameService fileNames)
        => fileNames.StickyOutfitFile;

    public void Save(Stream stream)
    {
        // Copy under a lock so a torn enumeration cannot happen if the framework thread mutates _entries
        // while Luna writes this file in the background.
        List<(string Key, Entry Entry)> snapshot;
        lock (_sync)
            snapshot = _entries.Select(kv => (kv.Key, kv.Value)).ToList();

        using var j = new Utf8JsonWriter(stream, JsonFunctions.WriterOptions);
        j.WriteStartObject();
        j.WriteNumber("Version"u8, CurrentVersion);
        j.WriteStartArray("Characters"u8);
        foreach (var (key, entry) in snapshot)
        {
            j.WriteStartObject();
            j.WriteString("Character"u8, key);
            j.WriteString("AutomationSet"u8, entry.Key.SetName);
            j.WriteNumber("Job"u8, entry.Key.Job);
            j.WriteNumber("Gearset"u8, entry.Key.Gearset);
            if (entry.FixedCustomize is not 0)
                j.WriteNumber("FixedCustomize"u8, (ulong)entry.FixedCustomize);
            j.WritePropertyName("Design"u8);
            entry.Design.Serialize(j);
            j.WriteEndObject();
        }

        j.WriteEndArray();
        j.WriteEndObject();
        _savePending = false;
    }

    private void Load()
    {
        var file = _saveService.FileNames.StickyOutfitFile;
        lock (_sync)
            _entries.Clear();
        if (!File.Exists(file))
            return;

        try
        {
            var text    = File.ReadAllBytes(file);
            using var obj = JsonDocument.Parse(text, JsonFunctions.DocumentOptions);
            var root    = obj.RootElement;
            var version = root.TryGetProperty("Version"u8, out var v) && v.TryGetInt32(out var vi) ? vi : 0;
            if (version is not CurrentVersion)
            {
                Glamourer.Log.Warning($"[StickyOutfit] Unknown sticky outfit file version {version}, ignoring and leaving the file untouched.");
                _saveBlocked = true;
                return;
            }

            if (!root.TryGetProperty("Characters"u8, out var characters) || characters.ValueKind is not JsonValueKind.Array)
                return;

            foreach (var c in characters.EnumerateArray())
            {
                try
                {
                    var key = c.TryGetProperty("Character"u8, out var k) ? k.GetString() : null;
                    if (string.IsNullOrEmpty(key) || !c.TryGetProperty("Design"u8, out var d))
                        continue;

                    var setName = c.TryGetProperty("AutomationSet"u8, out var s) ? s.GetString() ?? string.Empty : string.Empty;
                    var job     = c.TryGetProperty("Job"u8,           out var jb) && jb.TryGetByte(out var jv) ? jv : (byte)0;
                    var gearset = c.TryGetProperty("Gearset"u8,       out var g) && g.TryGetInt32(out var gv) ? gv : -1;
                    var design  = DesignBase.LoadDesignBase(_customize, _items, d);
                    // Optional, absent in files written before 1.7.1.313.
                    var fixedCustomize = c.TryGetProperty("FixedCustomize"u8, out var fc) && fc.TryGetUInt64(out var fcv)
                        ? (CustomizeFlag)fcv & CustomizeFlagExtensions.All
                        : 0;
                    // GearsetRelevant is only evaluated for the current key, so it does not need to be stored.
                    lock (_sync)
                        _entries[key] = new Entry(design, new AutomationKey(setName, job, gearset, false), fixedCustomize);
                }
                catch (Exception ex)
                {
                    Glamourer.Log.Warning($"[StickyOutfit] Could not load a sticky outfit entry:\n{ex}");
                }
            }
        }
        catch (Exception ex)
        {
            _saveBlocked = true;
            Glamourer.Log.Error($"[StickyOutfit] Could not read sticky outfit file, leaving it untouched:\n{ex}");
        }
    }

    #endregion
}
