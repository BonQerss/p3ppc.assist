using p3ppc.assist.Template;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Memory.SigScan.ReloadedII.Interfaces;
using Reloaded.Mod.Interfaces;
using Reloaded.Mod.Interfaces.Internal;
using System;
using System.Linq;
using Assembly = System.Reflection.Assembly;
using BindingFlags = System.Reflection.BindingFlags;
using MethodInfo = System.Reflection.MethodInfo;
using System.Runtime.InteropServices;
using System.Threading;
using IReloadedHooks = Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks;

namespace p3ppc.assist;

public unsafe class Mod : ModBase
{
    private const string BattleControlsModId = "p3ppc.p3rbattlecontrols";
    private const string BattleControlsAssemblyName = "p3ppc.p3rbattlecontrols";
    private const string BattleControlsPersonaInteropTypeName = "p3ppc.p3rbattlecontrols.PersonaSwitchInterop";

    private const int InputRB = 0x0800;

    private const int TaskArgsOffset = 0x48;
    private const int TurnMainMenuOffset = 0x198;
    private const int TurnBtlInfoOffset = 0xE8;

    private const int BtlInfoCurrentActionOffset = 0xB60;
    private const int SkillMenuOffset = 0x278;
    private const int SkillListOffset = 0xBCA;
    private const int SkillCountOffset = 0xBDA;

    private const int ActionFlagsOffset = 0x1C;
    private const int ActionLiveOffset = 0x38;

    private const int TargetNodeLiveOffset = 0x38;
    private const int LiveSideOffset = 0xA2;
    private const int LiveMemberOffset = 0xA4;
    private const int LiveDataOffset = 0xCE0;

    private const int MenuSelectedOffset = 0x04;
    private const int MenuNumOptionsOffset = 0x08;

    private const int PersonaCount = 12;
    private const int PersonaSize = 0x34;
    private const int PersonaIdOffset = 0x02;
    private const int PersonaSkillsOffset = 0x0C;
    private const int PersonaSkillCount = 8;
    private const int MaxNormalSkillId = 0x1CF;

    private const short MaleProtagonist = 1;
    private const short FemaleProtagonist = 99;
    private const ushort PersonaSwitchPermission = 0x0400;
    private const uint Weak = 0x08000000;

    private const ushort MenuNoInput = 0;
    private const ushort MenuConfirm = 2;
    private const ushort MenuAnalyze = 4;
    private const ushort MenuWhosNext = 0x0B;
    private const short CommandSkill = 1;

    private const int InputContextLifetimeMs = 350;
    private const int RequestTimeoutMs = 15000;

    private enum AssistPhase
    {
        Idle = 0,
        Queued = 1,
        SelectingTarget = 2,
        TargetConfirmed = 3,
        Preparing = 4,
        OpeningSkills = 5
    }

    private IHook<TurnDelegate>? _turnHook;
    private IHook<MenuDelegate>? _menuHook;
    private IHook<TargetDelegate>? _targetHook;

    private ApplyAffinityDelegate? _applyAffinity;
    private SkillUsableDelegate? _skillUsable;
    private SkillDamageTypeDelegate? _skillDamageType;
    private PlaySoundEffectDelegate? _playSoundEffect;

    private InputLibraryBridge? _input;

    private readonly IModLoader? _modLoader;
    private readonly bool _hostedByBattleControls;

    private nint _mainMenu;
    private nint _btlInfo;
    private nint _skillMenu;
    private nint _action;
    private nint _activeMenu;

    private nint _equippedPersonaSlot;
    private nint _personaStock;
    private nint _analysisTable;

    private nint _targetNode;
    private nint _targetLive;
    private nint _targetData;

    private int _phase;
    private int _requestSequence;
    private int _requestTurnGeneration;
    private int _turnGeneration;
    private nint _requestAction;
    private long _requestStartedAt;
    private long _lastMainMenuPoll;
    private int _pendingSkillRow = -1;

    private volatile bool _enabled;
    private volatile bool _battleControlsHostAttached;

    private bool _personaInteropResolved;
    private Func<bool>? _battleControlsInstalled;
    private Func<bool>? _battleControlsCanSwitch;

    public Mod(ModContext context)
    {
        _modLoader = context.ModLoader;

        var scannerController = context.ModLoader.GetController<IStartupScanner>();
        if (scannerController == null || !scannerController.TryGetTarget(out var startupScanner))
        {
            context.Logger.WriteLine("[Battle Assist] ERROR: Reloaded SigScan is not ready.", System.Drawing.Color.Red);
            return;
        }

        Utils.Initialise(context.Logger, context.Configuration, startupScanner);

        IReloadedHooks? hooks = context.Hooks;
        if (hooks == null)
        {
            Utils.LogError("Reloaded.Hooks is unavailable.");
            return;
        }

        _hostedByBattleControls = IsModActive(context.ModLoader, BattleControlsModId);
        BattleAssistInterop.Bind(this);

        try
        {
            QueueNativeScans(hooks);
            StartInputBridgeSafely();

            context.ModLoader.OnModLoaderInitialized += OnModLoaderInitialized;
            Utils.LogDebug("Waiting for startup scans.");
        }
        catch (Exception ex)
        {
            _enabled = false;
            Utils.LogError("Initialization failed", ex);
        }
    }

    private void QueueNativeScans(IReloadedHooks hooks)
    {
        Utils.SigScan("0F B7 05 ?? ?? ?? ?? 48 8D 0D ?? ?? ?? ?? BF 04 00 00 00 66 89 83 F8 07 00 00", "Persona storage", address =>
        {
            _equippedPersonaSlot = (nint)Utils.GetGlobalAddress(address + 3);
            _personaStock = (nint)Utils.GetGlobalAddress(address + 10);
            TryEnableAfterScans();
        });

        Utils.SigScan("48 8D 35 ?? ?? ?? ?? F3 44 0F 10 3D ?? ?? ?? ?? 45 0F 28 D1 45 0F 28 C1", "Analyze damage type table", address =>
        {
            _analysisTable = (nint)Utils.GetGlobalAddress(address + 3);
            TryEnableAfterScans();
        });

        Utils.SigScan("40 53 57 41 54 41 55 41 56 48 83 EC 20 48 8B F9 4C 0F BF E2 48 8D 0D ?? ?? ?? ??", "ApplyPassiveAffinityModifier", address =>
        {
            _applyAffinity = Marshal.GetDelegateForFunctionPointer<ApplyAffinityDelegate>(address);
            TryEnableAfterScans();
        });

        Utils.SigScan("48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 20 48 89 CF 0F B7 F2 48 8D 0D ?? ?? ?? ??", "skill usability", address =>
        {
            _skillUsable = Marshal.GetDelegateForFunctionPointer<SkillUsableDelegate>(address);
            TryEnableAfterScans();
        });

        Utils.SigScan("48 89 5C 24 08 57 48 83 EC 20 48 89 CF 0F B7 DA 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 85 FF", "Skill Damage Type", address =>
        {
            _skillDamageType = Marshal.GetDelegateForFunctionPointer<SkillDamageTypeDelegate>(address);
            TryEnableAfterScans();
        });

        Utils.SigScan("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC 20 0F B7 F9 0F BF DA 48 8D 0D ?? ?? ?? ?? 41 0F B7 F1 41 0F B7 E8 E8 ?? ?? ?? ?? 89 DA", "PlaySoundEffect", address =>
        {
            _playSoundEffect = hooks.CreateWrapper<PlaySoundEffectDelegate>(address, out _);
            TryEnableAfterScans();
        });

        Utils.SigScan("40 53 48 83 EC 20 48 8B D9 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 66 83 7B ?? 00", "Target Picker", address =>
        {
            _targetHook = hooks.CreateHook<TargetDelegate>(OnTarget, address).Activate();
            TryEnableAfterScans();
        });

        if (!_hostedByBattleControls)
        {
            Utils.SigScan("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC 60 48 8B 05 ?? ?? ?? ?? 48 31 E0 48 89 44 24 ?? 48 89 CB", "Battle Turn Init", address =>
            {
                _turnHook = hooks.CreateHook<TurnDelegate>(OnTurn, address).Activate();
                TryEnableAfterScans();
            });

            Utils.SigScan("40 53 57 48 83 EC 48 48 8B D9 8B FA 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 44 0F B7 53 ??", "Battle Menu Input", address =>
            {
                _menuHook = hooks.CreateHook<MenuDelegate>(OnMenu, address).Activate();
                TryEnableAfterScans();
            });
        }
    }

    private void TryEnableAfterScans()
    {
        bool nativeReady = _equippedPersonaSlot != 0 && _personaStock != 0 && _analysisTable != 0 && _applyAffinity != null && _skillUsable != null && _skillDamageType != null && _playSoundEffect != null && _targetHook != null;

        bool hookReady = _hostedByBattleControls || (_turnHook != null && _menuHook != null);

        if (!nativeReady || !hookReady)
        {
            return;
        }

        if (!Utils.IsReadable(_equippedPersonaSlot, 2) || !Utils.IsReadable(_personaStock, (nuint)(PersonaCount * PersonaSize)) || !Utils.IsReadable(_analysisTable, 18))
        {
            Utils.LogError("Persona and Analyze data cannot be read.");
            return;
        }

        _enabled = !_hostedByBattleControls || _battleControlsHostAttached;
        Utils.LogDebug("Assist scans are ready.");
    }

    private void StartInputBridgeSafely()
    {
        if (_modLoader == null || _input != null)
        {
            return;
        }

        try
        {
            _input = new InputLibraryBridge(_modLoader);
            _input.Input += OnInput;
            _input.Start();
            Utils.LogDebug("Input Library bridge attached.");
        }
        catch (Exception ex)
        {
            _input = null;
            Utils.LogWarning($"Input Library is not ready: {ex.Message}");
        }
    }

    private void OnModLoaderInitialized()
    {
        try
        {
            StartInputBridgeSafely();
            ResolveBattleControlsPersonaInterop();

            if (_hostedByBattleControls)
            {
                if (!_battleControlsHostAttached)
                {
                    _enabled = false;
                    Utils.LogError("Battle Controls did not link, so Assist is off.");
                }
                else
                {
                    _enabled = true;
                    Utils.LogDebug("Battle Controls linked, so Assist is on.");
                }
            }
        }
        catch (Exception ex)
        {
            _enabled = false;
            Utils.LogException("Mod-loader initialization failed.", ex);
        }
    }

    internal bool AttachBattleControlsHost()
    {
        if (!_hostedByBattleControls)
        {
            Utils.LogWarning("Battle Controls linked too late, so Assist kept its own hooks.");
            return false;
        }

        _battleControlsHostAttached = true;
        _enabled = true;
        ResolveBattleControlsPersonaInterop();
        Utils.LogDebug("Battle Controls owns the shared battle hooks.");
        return true;
    }

    internal void HostedTurnInitialized(nint task, nint action)
    {
        if (!_hostedByBattleControls || !_battleControlsHostAttached)
        {
            return;
        }

        CaptureTurnContext(task, action, "Battle Controls relay");
    }

    internal int HostedPreMenu(nint menu, int flags)
    {
        if (!_hostedByBattleControls || !_battleControlsHostAttached)
        {
            return -1;
        }

        return PreMenuCore(menu, flags);
    }

    internal ushort HostedPostMenu(nint menu, int flags, ushort nativeResult)
    {
        if (!_hostedByBattleControls || !_battleControlsHostAttached)
        {
            return nativeResult;
        }

        return PostMenuCore(menu, flags, nativeResult);
    }

    private void OnTurn(nint task, nint action)
    {
        try
        {
            _turnHook!.OriginalFunction(task, action);
            CaptureTurnContext(task, action, "standalone hook");
        }
        catch (Exception ex)
        {
            _enabled = false;
            ResetAssistState("managed exception in Turn hook", log: true);
            Utils.LogException("Battle turn handling failed.", ex);
        }
    }

    private void CaptureTurnContext(nint task, nint action, string source)
    {
        int generation = Interlocked.Increment(ref _turnGeneration);
        ResetAssistState($"new turn context #{generation}", log: false);
        Volatile.Write(ref _lastMainMenuPoll, 0);
        Volatile.Write(ref _activeMenu, 0);

        _action = 0;
        _btlInfo = 0;
        _mainMenu = 0;
        _skillMenu = 0;

        if (task == 0 || action == 0)
        {
            return;
        }

        if (!Utils.TryRead(task + TaskArgsOffset, out nint args) || args == 0)
        {
            Utils.LogWarning($"Turn {generation} was dropped because task data cannot be read.");
            return;
        }

        nint btlInfo = args + TurnBtlInfoOffset;
        nint mainMenu = args + TurnMainMenuOffset;
        nint skillMenu = btlInfo + SkillMenuOffset;

        if (!Utils.IsReadable(btlInfo, 0xC00) || !Utils.IsReadable(mainMenu, 0x50) || !Utils.IsReadable(skillMenu, 0x50))
        {
            Utils.LogWarning($"Turn {generation} was dropped because battle data cannot be read.");
            return;
        }

        if (!Utils.TryRead(btlInfo + BtlInfoCurrentActionOffset, out nint btlAction) || btlAction != action)
        {
            Utils.LogWarning($"Turn {generation} was dropped because the action changed.");
            return;
        }

        _action = action;
        _btlInfo = btlInfo;
        _mainMenu = mainMenu;
        _skillMenu = skillMenu;

    }

    private void OnInput(int input, bool risingEdge, bool keyboard)
    {
        if (!_enabled || !risingEdge || (input & InputRB) == 0)
        {
            return;
        }

        if (Volatile.Read(ref _activeMenu) == _skillMenu && _skillMenu != 0)
        {
            return;
        }

        if (_mainMenu == 0 || Volatile.Read(ref _activeMenu) != _mainMenu)
        {
            return;
        }

        if (Environment.TickCount64 - Volatile.Read(ref _lastMainMenuPoll) > InputContextLifetimeMs)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _phase, (int)AssistPhase.Queued, (int)AssistPhase.Idle) != (int)AssistPhase.Idle)
        {
            Utils.LogDebug($"RB ignored because Assist phase is {(AssistPhase)Volatile.Read(ref _phase)}.");
            return;
        }

        BeginRequest("Input Library RB");
    }

    private ushort OnMenu(nint menu, int flags)
    {
        try
        {
            int pre = PreMenuCore(menu, flags);
            if (pre >= 0)
            {
                return (ushort)pre;
            }

            bool traceNative = IsAssistRequestActive();
            if (traceNative)
            {
            }

            ushort result = _menuHook!.OriginalFunction(menu, flags);

            if (traceNative)
            {
            }

            return PostMenuCore(menu, flags, result);
        }
        catch (Exception ex)
        {
            Utils.LogException("Battle menu handling failed.", ex);
            ResetAssistState("managed exception in Menu hook", log: true);

            try
            {
                return _menuHook?.OriginalFunction(menu, flags) ?? MenuNoInput;
            }
            catch (Exception fallbackEx)
            {
                Utils.LogException("Battle menu fallback failed.", fallbackEx);
                return MenuNoInput;
            }
        }
    }

    private int PreMenuCore(nint menu, int flags)
    {
        Volatile.Write(ref _activeMenu, menu);

        if (!_enabled)
        {
            return -1;
        }

        ExpireRequestIfNeeded();

        if (menu == _skillMenu && _skillMenu != 0)
        {
            ApplyPendingSkillSelection(menu);
            return -1;
        }

        if (menu != _mainMenu || _mainMenu == 0)
        {
            return -1;
        }

        Volatile.Write(ref _lastMainMenuPoll, Environment.TickCount64);

        if (CurrentPhase != AssistPhase.TargetConfirmed)
        {
            return -1;
        }

        if (!ValidateRequestTurnContext("preparing selected target"))
        {
            PlayFailureSoundSafely();
            ResetAssistState("request context became stale before prepare", log: true);
            return MenuNoInput;
        }

        if (!Utils.IsWritable(menu + MenuSelectedOffset, 2))
        {
            Utils.LogError("The main menu cannot be changed, so the request was canceled.");
            PlayFailureSoundSafely();
            ResetAssistState("main menu Selected is not writable", log: true);
            return MenuNoInput;
        }

        nint targetLive = _targetLive;
        nint targetData = _targetData;

        SetPhase(AssistPhase.Preparing, "target confirmed; beginning weakness search");

        if (!PrepareAssist(targetLive, targetData))
        {
            PlayFailureSoundSafely();
            ResetAssistState("no safe usable weak skill found", log: true);
            return MenuNoInput;
        }

        if (!Utils.TryWrite(menu + MenuSelectedOffset, CommandSkill))
        {
            Utils.LogError("Could not write the Skill command to the main menu.");
            ResetAssistState("failed to select Skill command", log: true);
            return MenuNoInput;
        }

        SetPhase(AssistPhase.OpeningSkills, "weak skill prepared; asking native menu to open Skills");
        return MenuConfirm;
    }

    private ushort PostMenuCore(nint menu, int flags, ushort nativeResult)
    {
        if (!_enabled)
        {
            return nativeResult;
        }

        if (menu != _mainMenu || _mainMenu == 0)
        {
            return nativeResult;
        }

        Volatile.Write(ref _lastMainMenuPoll, Environment.TickCount64);
        ExpireRequestIfNeeded();

        AssistPhase phase = CurrentPhase;

        if (phase is AssistPhase.SelectingTarget or AssistPhase.TargetConfirmed or AssistPhase.Preparing or AssistPhase.OpeningSkills)
        {
            return nativeResult == MenuWhosNext ? MenuNoInput : nativeResult;
        }

        bool nativeRb = nativeResult == MenuWhosNext;
        bool queuedFallback = phase == AssistPhase.Queued;

        if (!nativeRb && !queuedFallback)
        {
            return nativeResult;
        }

        if (!nativeRb && queuedFallback && nativeResult != MenuNoInput)
        {
            ResetAssistState($"queued RB collided with native menu result 0x{nativeResult:X}", log: true);
            return nativeResult;
        }

        if (phase == AssistPhase.Idle)
        {
            if (Interlocked.CompareExchange(ref _phase, (int)AssistPhase.Queued, (int)AssistPhase.Idle) == (int)AssistPhase.Idle)
            {
                BeginRequest("native RB/Who's Next");
            }
        }

        if (!ValidateRequestTurnContext("starting Analyze target picker"))
        {
            PlayFailureSoundSafely();
            ResetAssistState("invalid turn context at target-picker start", log: true);
            return MenuNoInput;
        }

        _targetNode = 0;
        SetPhase(AssistPhase.SelectingTarget, "replacing Who's Next with native Analyze target picker");
        return MenuAnalyze;
    }

    private void BeginRequest(string source)
    {
        _requestSequence = Interlocked.Increment(ref _requestSequenceCounter);
        _requestTurnGeneration = Volatile.Read(ref _turnGeneration);
        _requestAction = _action;
        _requestStartedAt = Environment.TickCount64;
        _targetNode = 0;
        _targetLive = 0;
        _targetData = 0;
        Interlocked.Exchange(ref _pendingSkillRow, -1);

    }

    private int _requestSequenceCounter;

    private void OnTarget(nint state)
    {
        if (state == 0)
        {
            Utils.LogError("The target hook got no controller, so the game call was skipped.");
            ResetAssistState("null target controller", log: true);
            return;
        }

        bool assistActive = _enabled && CurrentPhase == AssistPhase.SelectingTarget;
        ushort oldState = 0;

        if (assistActive)
        {
            if (!Utils.TryRead(state + 2, out oldState))
            {
                Utils.LogError($"The target controller state cannot be read.");
                ResetAssistState("unreadable target controller", log: true);
                assistActive = false;
            }
            else
            {
            }
        }

        _targetHook!.OriginalFunction(state);

        if (!assistActive || CurrentPhase != AssistPhase.SelectingTarget)
        {
            return;
        }


        if (!ValidateRequestTurnContext("target picker returned"))
        {
            ResetAssistState("turn changed while target picker was open", log: true);
            return;
        }

        if (!Utils.TryRead(state + 2, out ushort newState))
        {
            Utils.LogError("Could not read the target picker result.");
            ResetAssistState("target result unreadable", log: true);
            return;
        }


        if (oldState != 0 || newState == 0)
        {
            return;
        }

        if (newState == 2)
        {
            ResetAssistState("target selection canceled by user", log: true);
            return;
        }

        if (newState != 1)
        {
            Utils.LogWarning($"Target result {newState} was not expected, so the game state was kept.");
            ResetAssistState("unexpected target result", log: true);
            return;
        }

        if (!Utils.TryRead(state + 0x10, out nint node) || !TryGetEnemyContext(node, out nint targetLive, out nint targetData))
        {
            Utils.LogWarning($"The Analyze target changed, so the game result was kept.");
            ResetAssistState("confirmed target failed validation", log: true);
            return;
        }

        _targetNode = node;
        _targetLive = targetLive;
        _targetData = targetData;

        SetPhase(AssistPhase.TargetConfirmed, $"enemy confirmed node=0x{(nuint)node:X}, live=0x{(nuint)targetLive:X}, data=0x{(nuint)targetData:X}");

        if (!Utils.TryWrite(state + 2, (ushort)2))
        {
            Utils.LogError("Analyze could not be canceled, so the game path was kept.");
            ResetAssistState("target result was not writable", log: true);
        }
        else
        {
            Utils.LogDebug("Analyze now uses the game cancel path.");
        }
    }

    private bool PrepareAssist(nint targetLive, nint targetData)
    {
        if (_applyAffinity == null || _skillUsable == null || _skillDamageType == null || _analysisTable == 0)
        {
            Utils.LogError("Weakness helpers are incomplete.");
            return false;
        }

        if (!TryGetActorContext(out nint actorLive, out nint actorData, out short member))
        {
            Utils.LogWarning("Current actor validation failed.");
            return false;
        }

        if (!TryValidateCapturedEnemyContext(targetLive, targetData))
        {
            Utils.LogWarning("Target data changed; weakness scan skipped.");
            return false;
        }


        if (IsProtagonistMember(member))
        {
            return PrepareProtagonistAssist(actorData, targetData);
        }

        if (member >= 2 && member <= 10)
        {
            return PreparePartyMemberAssist(member, actorData, targetData);
        }

        Utils.LogWarning($"Member {member} is not a valid battle actor.");
        return false;
    }

    private bool PreparePartyMemberAssist(short member, nint actorData, nint targetData)
    {
        if (!Utils.TryRead(_btlInfo + SkillCountOffset, out short nativeCount))
        {
            Utils.LogWarning("Party skill count cannot be read.");
            return false;
        }

        int count = nativeCount;
        if (count <= 0)
        {
            Utils.LogDebug($"Assist found no current skills for party member {member}.");
            return false;
        }

        if (count > PersonaSkillCount)
        {
            Utils.LogError($"Skill count {count} exceeds {PersonaSkillCount}; request canceled.");
            return false;
        }

        for (int row = 0; row < count; row++)
        {
            if (!Utils.TryRead(_btlInfo + SkillListOffset + row * 2, out short skill))
            {
                Utils.LogWarning($"Party skill row {row} cannot be read.");
                return false;
            }

            if (!IsNormalSkillId(skill))
            {
                continue;
            }

            if (!TryEvaluateWeakSkill(actorData, targetData, skill, out bool weak))
            {
                return false;
            }

            if (!weak)
            {
                continue;
            }

            Interlocked.Exchange(ref _pendingSkillRow, row);
            Utils.LogDebug($"Assist selected member {member}, skill {skill}, row {row}.");
            return true;
        }

        Utils.LogDebug($"Assist found no weak skill for member {member}.");
        return false;
    }

    private bool PrepareProtagonistAssist(nint actorData, nint targetData)
    {
        if (!Utils.TryRead(_equippedPersonaSlot, out short originalSlotShort))
        {
            Utils.LogWarning("The equipped Persona slot cannot be read.");
            return false;
        }

        int originalSlot = originalSlotShort;
        if ((uint)originalSlot >= PersonaCount || !IsPersonaSlotUsed(originalSlot))
        {
            Utils.LogWarning($"Persona slot {originalSlot} is empty or not valid.");
            return false;
        }

        bool battleControlsActive;
        bool canSwitchPersona = GetSharedPersonaSwitchPermission(out battleControlsActive);

        int chosenSlot = -1;
        short chosenSkill = 0;
        int passes = canSwitchPersona ? PersonaCount : 1;


        for (int pass = 0; pass < passes; pass++)
        {
            int slot = (originalSlot + pass) % PersonaCount;
            if (!IsPersonaSlotUsed(slot))
            {
                continue;
            }

            for (int i = 0; i < PersonaSkillCount; i++)
            {
                nint skillAddress = _personaStock + slot * PersonaSize + PersonaSkillsOffset + i * 2;

                if (!Utils.TryRead(skillAddress, out short skill))
                {
                    Utils.LogWarning($"Persona slot {slot} skill {i} cannot be read.");
                    return false;
                }

                if (!IsNormalSkillId(skill))
                {
                    continue;
                }

                if (!TryEvaluateWeakSkill(actorData, targetData, skill, out bool weak))
                {
                    return false;
                }

                if (!weak)
                {
                    continue;
                }

                chosenSlot = slot;
                chosenSkill = skill;
                break;
            }

            if (chosenSlot >= 0)
            {
                break;
            }
        }

        if (chosenSlot < 0)
        {
            Utils.LogDebug(!canSwitchPersona ? "No weak skill can be used and Persona switching is locked." : "No weakness skill is usable.");
            return false;
        }

        bool switchedPersona = chosenSlot != originalSlot;
        if (switchedPersona && !GetSharedPersonaSwitchPermission(out battleControlsActive))
        {
            Utils.LogDebug("The Persona switch is no longer ready.");
            return false;
        }

        if (!TrySnapshotSkillList(out SkillListSnapshot snapshot))
        {
            Utils.LogWarning("Could not snapshot the skill list before switching Persona.");
            return false;
        }

        if (!Utils.TryWrite(_equippedPersonaSlot, (short)chosenSlot))
        {
            Utils.LogError("The equipped Persona slot cannot be changed.");
            return false;
        }


        if (!RebuildSkillList(chosenSlot))
        {
            RestorePersonaAndSkillList(originalSlot, snapshot, "skill-list rebuild failed");
            return false;
        }

        int row = FindSkillRow(chosenSkill);
        if (row < 0)
        {
            RestorePersonaAndSkillList(originalSlot, snapshot, "chosen skill missing after rebuild");
            Utils.LogWarning($"Skill {chosenSkill} was missing after Persona slot {chosenSlot} was rebuilt.");
            return false;
        }

        Interlocked.Exchange(ref _pendingSkillRow, row);

        if (switchedPersona)
        {
            if (!battleControlsActive && !MarkPersonaSwitchConsumed())
            {
                RestorePersonaAndSkillList(originalSlot, snapshot, "standalone switch flag write failed");
                Interlocked.Exchange(ref _pendingSkillRow, -1);
                return false;
            }

            PlaySuccessSoundSafely();
        }

        Utils.LogDebug($"Assist selected Persona slot {chosenSlot}, skill {chosenSkill}, row {row}.");

        return true;
    }

    private bool TryEvaluateWeakSkill(nint actorData, nint targetData, short skill, out bool weak)
    {
        weak = false;

        if (_skillUsable == null || _skillDamageType == null || _applyAffinity == null)
        {
            return false;
        }

        try
        {
            int usableResult = _skillUsable(actorData, (ushort)skill);

            if (usableResult != 0)
            {
                return true;
            }

            short damageType = _skillDamageType(actorData, (ushort)skill);

            if (FindAnalysisElement(damageType) < 0)
            {
                return true;
            }

            uint affinity = _applyAffinity(targetData, damageType);

            weak = (affinity & Weak) != 0;
            return true;
        }
        catch (Exception ex)
        {
            Utils.LogException($"weakness evaluation for skill {skill}", ex);
            return false;
        }
    }

    private void ApplyPendingSkillSelection(nint menu)
    {
        int row = Interlocked.Exchange(ref _pendingSkillRow, -1);
        if (row < 0)
        {
            return;
        }

        if (!ValidateRequestTurnContext("applying Skill-menu cursor"))
        {
            ResetAssistState("turn context changed before Skill-menu cursor write", log: true);
            return;
        }

        if (!Utils.TryRead(_btlInfo + SkillCountOffset, out short count) || count <= 0 || count > PersonaSkillCount || row >= count)
        {
            Utils.LogWarning($"Skill row {row} is invalid for count {count}.");
            ResetAssistState("invalid deferred skill row", log: true);
            return;
        }

        if (!Utils.TryWrite(menu + MenuSelectedOffset, (short)row))
        {
            Utils.LogError($"The skill menu selection cannot be changed.");
            ResetAssistState("failed Skill-menu cursor write", log: true);
            return;
        }

        Utils.LogDebug($"Skill cursor moved to weak row {row}.");
        ResetAssistState("Assist completed; native Skill menu owns control", log: true);
    }

    private bool TrySnapshotSkillList(out SkillListSnapshot snapshot)
    {
        snapshot = default;

        if (!Utils.TryRead(_btlInfo + SkillCountOffset, out short count) || !Utils.TryRead(_skillMenu + MenuNumOptionsOffset, out short menuOptions))
        {
            return false;
        }

        short[] skills = new short[PersonaSkillCount];
        for (int i = 0; i < PersonaSkillCount; i++)
        {
            if (!Utils.TryRead(_btlInfo + SkillListOffset + i * 2, out skills[i]))
            {
                return false;
            }
        }

        snapshot = new SkillListSnapshot(skills, count, menuOptions);
        return true;
    }

    private bool RebuildSkillList(int slot)
    {
        if ((uint)slot >= PersonaCount || !Utils.IsWritable(_btlInfo + SkillListOffset, (nuint)(PersonaSkillCount * 2)) || !Utils.IsWritable(_btlInfo + SkillCountOffset, 2) || !Utils.IsWritable(_skillMenu + MenuNumOptionsOffset, 2))
        {
            Utils.LogError("Battle skill list is not writable.");
            return false;
        }

        short[] output = new short[PersonaSkillCount];
        int count = 0;

        for (int i = 0; i < PersonaSkillCount; i++)
        {
            nint skillAddress = _personaStock + slot * PersonaSize + PersonaSkillsOffset + i * 2;

            if (!Utils.TryRead(skillAddress, out short skill))
            {
                return false;
            }

            if (skill > 0)
            {
                output[count++] = skill;
            }
        }

        for (int i = 0; i < PersonaSkillCount; i++)
        {
            if (!Utils.TryWrite(_btlInfo + SkillListOffset + i * 2, output[i]))
            {
                return false;
            }
        }

        if (!Utils.TryWrite(_btlInfo + SkillCountOffset, (short)count) || !Utils.TryWrite(_skillMenu + MenuNumOptionsOffset, (short)count))
        {
            return false;
        }

        return true;
    }

    private void RestorePersonaAndSkillList(int originalSlot, SkillListSnapshot snapshot, string reason)
    {
        Utils.LogWarning($"Persona changes were undone because {reason}.");

        Utils.TryWrite(_equippedPersonaSlot, (short)originalSlot);

        if (snapshot.Skills != null)
        {
            for (int i = 0; i < Math.Min(snapshot.Skills.Length, PersonaSkillCount); i++)
            {
                Utils.TryWrite(_btlInfo + SkillListOffset + i * 2, snapshot.Skills[i]);
            }
        }

        Utils.TryWrite(_btlInfo + SkillCountOffset, snapshot.Count);
        Utils.TryWrite(_skillMenu + MenuNumOptionsOffset, snapshot.MenuOptions);
    }

    private int FindSkillRow(short skill)
    {
        if (!Utils.TryRead(_btlInfo + SkillCountOffset, out short nativeCount))
        {
            return -1;
        }

        int count = nativeCount;
        if (count < 0 || count > PersonaSkillCount)
        {
            return -1;
        }

        for (int i = 0; i < count; i++)
        {
            if (!Utils.TryRead(_btlInfo + SkillListOffset + i * 2, out short rowSkill))
            {
                return -1;
            }

            if (rowSkill == skill)
            {
                return i;
            }
        }

        return -1;
    }

    private bool IsPersonaSlotUsed(int slot)
    {
        if ((uint)slot >= PersonaCount || _personaStock == 0)
        {
            return false;
        }

        return Utils.TryRead(_personaStock + slot * PersonaSize + PersonaIdOffset, out short personaId) && personaId > 0;
    }

    private int FindAnalysisElement(short damageType)
    {
        for (int i = 0; i < 9; i++)
        {
            if (!Utils.TryRead(_analysisTable + i * 2, out short tableType))
            {
                return -1;
            }

            if (tableType == damageType)
            {
                return i;
            }
        }

        return -1;
    }

    private bool TryGetActorContext(out nint actorLive, out nint actorData, out short member)
    {
        actorLive = 0;
        actorData = 0;
        member = 0;

        if (!ValidateCurrentTurnContextNoRequest("actor lookup"))
        {
            return false;
        }

        if (!Utils.TryRead(_action + ActionLiveOffset, out actorLive) || actorLive == 0)
        {
            return false;
        }

        if (!Utils.TryRead(actorLive + LiveSideOffset, out byte side) || side != 0)
        {
            return false;
        }

        if (!Utils.TryRead(actorLive + LiveMemberOffset, out member))
        {
            return false;
        }

        if (!Utils.TryRead(actorLive + LiveDataOffset, out actorData) || actorData == 0)
        {
            return false;
        }

        return Utils.IsReadable(actorData, 0x20);
    }

    private static bool TryGetEnemyContext(nint node, out nint live, out nint data)
    {
        live = 0;
        data = 0;

        if (node == 0 || !Utils.TryRead(node + TargetNodeLiveOffset, out live) || live == 0)
        {
            return false;
        }

        if (!Utils.TryRead(live + LiveSideOffset, out byte side) || side == 0)
        {
            return false;
        }

        if (!Utils.TryRead(live + LiveDataOffset, out data) || data == 0)
        {
            return false;
        }

        return Utils.IsReadable(data, 0x20);
    }

    private static bool TryValidateCapturedEnemyContext(nint live, nint expectedData)
    {
        if (live == 0 || expectedData == 0)
        {
            return false;
        }

        if (!Utils.TryRead(live + LiveSideOffset, out byte side) || side == 0)
        {
            return false;
        }

        if (!Utils.TryRead(live + LiveDataOffset, out nint currentData) || currentData == 0 || currentData != expectedData)
        {
            return false;
        }

        return Utils.IsReadable(expectedData, 0x20);
    }

    private bool ValidateRequestTurnContext(string stage)
    {
        if (_requestTurnGeneration != Volatile.Read(ref _turnGeneration) || _requestAction == 0 || _requestAction != _action)
        {
            Utils.LogWarning($"Old Assist request dropped at {stage}.");
            return false;
        }

        return ValidateCurrentTurnContextNoRequest(stage);
    }

    private bool ValidateCurrentTurnContextNoRequest(string stage)
    {
        if (_action == 0 || _btlInfo == 0 || _mainMenu == 0 || _skillMenu == 0)
        {
            return false;
        }

        if (!Utils.TryRead(_btlInfo + BtlInfoCurrentActionOffset, out nint btlAction) || btlAction != _action)
        {
            Utils.LogWarning($"The battle action changed during {stage}, so the request was canceled.");
            return false;
        }

        return true;
    }

    private bool GetSharedPersonaSwitchPermission(out bool battleControlsActive)
    {
        battleControlsActive = false;

        ResolveBattleControlsPersonaInterop();

        try
        {
            if (_battleControlsInstalled != null && _battleControlsCanSwitch != null && _battleControlsInstalled())
            {
                battleControlsActive = true;
                return _battleControlsCanSwitch();
            }
        }
        catch (Exception ex)
        {
            Utils.LogException("Could not read Battle Controls Persona switching state.", ex);
        }

        return HasNativePersonaSwitchPermission();
    }

    private void ResolveBattleControlsPersonaInterop()
    {
        if (_personaInteropResolved)
        {
            return;
        }

        _personaInteropResolved = true;

        try
        {
            Assembly? assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => string.Equals(x.GetName().Name, BattleControlsAssemblyName, StringComparison.OrdinalIgnoreCase));

            Type? type = assembly?.GetType(BattleControlsPersonaInteropTypeName, throwOnError: false, ignoreCase: false);

            MethodInfo? installedGetter = type? .GetProperty("Installed", BindingFlags.Public | BindingFlags.Static)? .GetGetMethod();

            MethodInfo? canSwitchGetter = type? .GetProperty("CanSwitch", BindingFlags.Public | BindingFlags.Static)? .GetGetMethod();

            if (installedGetter != null && canSwitchGetter != null)
            {
                _battleControlsInstalled = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), installedGetter);
                _battleControlsCanSwitch = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), canSwitchGetter);
                Utils.LogDebug("Battle Controls Persona link is ready.");
            }
        }
        catch (Exception ex)
        {
            Utils.LogException("Could not connect to Battle Controls Persona switching.", ex);
        }
    }

    private bool HasNativePersonaSwitchPermission()
    {
        return _action != 0 && Utils.TryRead(_action + ActionFlagsOffset, out ushort flags) && (flags & PersonaSwitchPermission) != 0;
    }

    private bool MarkPersonaSwitchConsumed()
    {
        if (_action == 0 || !Utils.TryRead(_action + ActionFlagsOffset, out ushort flags))
        {
            return false;
        }

        ushort updated = (ushort)(flags & ~PersonaSwitchPermission);
        bool ok = Utils.TryWrite(_action + ActionFlagsOffset, updated);
        if (ok)
        {
        }
        return ok;
    }

    private void PlayFailureSoundSafely()
    {
        InvokeSoundSafely(0, 0, 0, 8, "failure/thud");
    }

    private void PlaySuccessSoundSafely()
    {
        InvokeSoundSafely(0, 0, 0, 1, "confirm/success");
    }

    private void InvokeSoundSafely(short param1, short param2, short param3, short param4, string description)
    {
        if (_playSoundEffect == null)
        {
            Utils.LogDebug($"The sound helper is not ready, so {description} was skipped.");
            return;
        }

        try
        {
            _playSoundEffect(param1, param2, param3, param4);
        }
        catch (Exception ex)
        {
            Utils.LogException($"PlaySoundEffect {description}", ex);
        }
    }

    private void ExpireRequestIfNeeded()
    {
        if (!IsAssistRequestActive() || _requestStartedAt == 0)
        {
            return;
        }

        long age = Environment.TickCount64 - _requestStartedAt;
        if (age <= RequestTimeoutMs)
        {
            return;
        }

        ResetAssistState($"request timed out after {age} ms", log: true);
    }

    private bool IsAssistRequestActive() => CurrentPhase != AssistPhase.Idle;

    private AssistPhase CurrentPhase => (AssistPhase)Volatile.Read(ref _phase);

    private void SetPhase(AssistPhase phase, string reason)
    {
        AssistPhase old = CurrentPhase;
        Volatile.Write(ref _phase, (int)phase);
    }

    private void ResetAssistState(string reason, bool log)
    {
        AssistPhase old = CurrentPhase;
        Volatile.Write(ref _phase, (int)AssistPhase.Idle);
        _targetNode = 0;
        _targetLive = 0;
        _targetData = 0;
        _requestAction = 0;
        _requestTurnGeneration = 0;
        _requestStartedAt = 0;
        Interlocked.Exchange(ref _pendingSkillRow, -1);

        if (log && old != AssistPhase.Idle)
        {
        }
    }

    private static bool IsNormalSkillId(short skill) => skill > 0 && skill <= MaxNormalSkillId;

    private static bool IsProtagonistMember(short member) => member == MaleProtagonist || member == FemaleProtagonist;

    private static bool IsModActive(IModLoader loader, string modId)
    {
        try
        {
            return loader.GetActiveMods().Any(x => string.Equals(x.Generic.ModId, modId, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            Utils.LogWarning($"Could not check {modId}: {ex.Message}");
            return false;
        }
    }

    private readonly struct SkillListSnapshot
    {
        public readonly short[] Skills;
        public readonly short Count;
        public readonly short MenuOptions;

        public SkillListSnapshot(short[] skills, short count, short menuOptions)
        {
            Skills = skills;
            Count = count;
            MenuOptions = menuOptions;
        }
    }

    [Function(CallingConventions.Microsoft)]
    private delegate void TurnDelegate(nint task, nint action);

    [Function(CallingConventions.Microsoft)]
    private delegate ushort MenuDelegate(nint menu, int flags);

    [Function(CallingConventions.Microsoft)]
    private delegate void TargetDelegate(nint state);

    [Function(CallingConventions.Microsoft)]
    private delegate uint ApplyAffinityDelegate(nint data, short damageType);

    [Function(CallingConventions.Microsoft)]
    private delegate int SkillUsableDelegate(nint data, ushort skill);

    [Function(CallingConventions.Microsoft)]
    private delegate void PlaySoundEffectDelegate(short param1, short param2, short param3, short param4);

    [Function(CallingConventions.Microsoft)]
    private delegate short SkillDamageTypeDelegate(nint data, ushort skill);

#pragma warning disable CS8618

    public override void ConfigurationUpdated(Config configuration)
    {
        Utils.UpdateConfiguration(configuration);
    }

    public Mod()
    {
    }
#pragma warning restore CS8618
}
