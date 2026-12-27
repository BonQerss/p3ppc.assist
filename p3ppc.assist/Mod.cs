using p3ppc.InputLibrary.Interfaces;
using p3ppc.assist.Configuration;
using p3ppc.assist.Template;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Memory.SigScan.ReloadedII.Interfaces;
using Reloaded.Mod.Interfaces;
using System.Runtime.InteropServices;
using Assembly = System.Reflection.Assembly;
using BindingFlags = System.Reflection.BindingFlags;
using MethodInfo = System.Reflection.MethodInfo;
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
    private const int LiveLinkedUnitOffset = 0xC70;
    private const int LiveDataOffset = 0xCE0;
    private const byte LinkedPersonaUnitSide = 2;

    private const int PickerResultOffset = 0x02;
    private const int PickerTargetOffset = 0x10;
    private const ushort PickerConfirmed = 1;
    private const ushort PickerCanceled = 2;

    // BtlMenuInfo, as used by BattleMenuInput and SetupBtlMenu.
    private const int MenuTopOffset = 0x02;
    private const int MenuSelectedOffset = 0x04;
    private const int MenuPageSizeOffset = 0x06;
    private const int MenuNumOptionsOffset = 0x08;

    private const int PersonaCount = 12;
    private const int PersonaSize = 0x34;
    private const int PersonaIdOffset = 0x02;
    private const int PersonaSkillsOffset = 0x0C;
    private const int SkillDataSize = 0x28;
    private const int SkillBattleFlagsOffset = 0x01;
    private const byte SkillBattleUsable = 0x02;
    private const int PassiveSkillStart = 0x1D0;
    private const int AnalysisElementCount = 9;

    private const short MaleProtagonist = 1;
    private const short FemaleProtagonist = 99;
    private const ushort PersonaSwitchPermission = 0x0400;
    private const int EnemyStatsRecordSize = 0x3E;
    private const int EnemyStatsScanOffset = 0x1E;
    private const int EnemyStatsCount = 0x1D0;
    private const byte EnemyAffinityHidden = 0x20;
    private const int AnalyzedEnemyBytes = 0x2C;
    private const uint Weak = 0x08000000;

    private const ushort MenuNoInput = 0;
    private const ushort MenuConfirm = 2;
    private const ushort MenuAnalyze = 4;
    private const ushort MenuWhosNext = 0x0B;
    private const short CommandSkill = 1;

    private const int InputContextLifetimeMs = 350;
    private const int RejectedInputSuppressionMs = 650;
    private const int QueuedTimeoutMs = 2000;
    private const int OpeningSkillsTimeoutMs = 15000;
    private const int OpeningSkillsMainMenuPolls = 30;

    private readonly record struct AssistPlan(short Member, short SkillId, int Row, int PersonaSlot,
        short PersonaId, int OriginalSlot, short OriginalPersonaId);

    private enum AssistPhase
    {
        Idle = 0,
        Queued = 1,
        SelectingTarget = 2,
        TargetConfirmed = 3,
        Preparing = 4,
        OpeningSkills = 5
    }

    private enum HookOwner
    {
        Undecided = 0,
        Assist = 1,
        BattleControls = 2
    }

    private enum SwitchOutcome
    {
        NotChanged,
        Committed,
        ChangedUnexpectedly
    }

    private IHook<TurnDelegate>? _turnHook;
    private IHook<MenuDelegate>? _menuHook;
    private IHook<TargetDelegate>? _targetHook;
    private NativeEquipPersonaDelegate? _nativeEquipPersona;
    private NativeUpdateBattlePersonaDelegate? _nativeUpdateBattlePersona;
    private NativeReorderPersonaStockDelegate? _nativeReorderPersonaStock;

    private ApplyAffinityDelegate? _applyAffinity;
    private SkillUsableDelegate? _skillUsable;
    private SkillDamageTypeDelegate? _skillDamageType;
    private PlaySoundEffectDelegate? _playSoundEffect;

    private readonly IReloadedHooks? _hooks;
    private readonly IModLoader? _modLoader;
    private IInputHook? _input;
    private int _keyboardInput;
    private int _controllerInput;
    private nint _turnAddress;
    private nint _menuAddress;
    private int _hookOwner;

    private nint _mainMenu;
    private nint _btlInfo;
    private nint _skillMenu;
    private nint _action;
    private nint _activeMenu;

    private nint _equippedPersonaSlot;
    private nint _personaStock;
    private nint _analysisTable;
    private nint _skillDataPointer;
    private nint _skillData;
    private nint _unitTblPointer;
    private readonly short[] _analysisTypes = new short[AnalysisElementCount];

    private nint _analyzedEnemies;
    private nint _analyzedEnemiesCheck;
    private long _rejectedMenuSuppressionUntil;

    private nint _targetLive;
    private nint _targetData;
    private AssistPlan? _validatedPlan;
    private short _requestOriginalPersonaId = -1;

    private int _cancelSoundPending;
    private int _rbPending;

    private int _phase;
    private long _phaseStartedAt;
    private int _openingSkillsMainMenuPolls;
    private int _requestTurnGeneration;
    private int _turnGeneration;
    private nint _requestAction;

    private int _pendingSkillRow = -1;
    private int _pendingSkillId = -1;
    private int _pendingPersonaId = -1;
    private readonly short[] _pendingSkills = new short[SkillList.Capacity];
    private int _pendingSkillCount;

    private volatile bool _enabled;
    private bool _warnedBattleControlsSwitch;

    private bool _personaInteropResolved;
    private Func<bool>? _battleControlsInstalled;
    private Func<bool>? _battleControlsCanSwitch;
    private Action? _battleControlsCommitNativeSwitch;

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

        _hooks = context.Hooks;
        if (_hooks == null)
        {
            Utils.LogError("Reloaded.Hooks is unavailable.");
            return;
        }

        BattleAssistInterop.Bind(this);

        try
        {
            QueueNativeScans(_hooks);
            AttachInputLibrary();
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
        });

        Utils.SigScan("48 8D 35 ?? ?? ?? ?? F3 44 0F 10 3D ?? ?? ?? ?? 45 0F 28 D1 45 0F 28 C1", "Analyze damage type table", address =>
        {
            _analysisTable = (nint)Utils.GetGlobalAddress(address + 3);
        });

        // MOV RAX,[UnitTbl] in the Analyze details renderer.
        Utils.SigScan("48 8B 05 ?? ?? ?? ?? 45 0F B7 F4 49 6B EE 3E F6 44 28 1E 02", "enemy data table", address =>
        {
            _unitTblPointer = (nint)Utils.GetGlobalAddress(address + 3);
        });

        // The game's per-enemy "analyzed" bits, as used by Analyze and the party AI.
        // Taken from both the clear and the read helper, which must agree.
        Utils.SigScan("40 53 48 83 EC 20 0F B7 D9 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8D 0D ?? ?? ?? ?? 8B C3 48 C1 E8 05 BA 01 00 00 00 4C 8D 04 81 8B CB 83 E1 1F D3 E2 F7 D2 41 21 10", "analyzed enemies", address =>
        {
            _analyzedEnemies = (nint)Utils.GetGlobalAddress(address + 24);
        });

        Utils.SigScan("40 53 48 83 EC 20 0F B7 D9 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 89 D9 48 8D 15 ?? ?? ?? ?? 83 E1 1F B8 01 00 00 00 D3 E0 89 D9 48 C1 E9 05 23 04 8A", "analyzed enemy check", address =>
        {
            _analyzedEnemiesCheck = (nint)Utils.GetGlobalAddress(address + 26);
        });

        Utils.SigScan("40 53 57 41 54 41 55 41 56 48 83 EC 20 48 8B F9 4C 0F BF E2 48 8D 0D ?? ?? ?? ??", "ApplyPassiveAffinityModifier", address =>
        {
            _applyAffinity = Marshal.GetDelegateForFunctionPointer<ApplyAffinityDelegate>(address);
        });

        Utils.SigScan("48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 20 48 89 CF 0F B7 F2 48 8D 0D ?? ?? ?? ??", "skill usability", address =>
        {
            _skillUsable = Marshal.GetDelegateForFunctionPointer<SkillUsableDelegate>(address);
        });

        Utils.SigScan("48 89 5C 24 08 57 48 83 EC 20 48 89 CF 0F B7 DA 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 85 FF", "skill damage type", address =>
        {
            _skillDamageType = Marshal.GetDelegateForFunctionPointer<SkillDamageTypeDelegate>(address);
        });

        // A skill data getter: bounds-checks the ID against 0x1D0, then MOV RAX,[SkillData].
        Utils.SigScan("40 53 48 83 EC 20 0F B7 D9 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? B8 D0 01 00 00 66 3B D8 72 ?? 8B 15 ?? ?? ?? ?? 48 8D 0D ?? ?? ?? ?? FF C2 E8 ?? ?? ?? ?? 0F B7 C3 48 8D 0C 80 48 8B 05 ?? ?? ?? ?? 0F B6 44 C8 08", "skill data table", address =>
        {
            _skillDataPointer = (nint)Utils.GetGlobalAddress(address + 61);
        });

        Utils.SigScan("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC 20 0F B7 F9 0F BF DA 48 8D 0D ?? ?? ?? ?? 41 0F B7 F1 41 0F B7 E8 E8 ?? ?? ?? ?? 89 DA", "PlaySoundEffect", address =>
        {
            _playSoundEffect = hooks.CreateWrapper<PlaySoundEffectDelegate>(address, out _);
        });

        // Finds the Persona's stock slot, then tail-jumps into the slot setter.
        Utils.SigScan("40 53 48 83 EC 20 0F B7 D9 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 0F B7 CB E8 ?? ?? ?? ?? 0F B7 C8 48 83 C4 20 5B E9 ?? ?? ?? ??", "native Persona equip by ID", address =>
        {
            _nativeEquipPersona = hooks.CreateWrapper<NativeEquipPersonaDelegate>(address, out _);
        });

        // Updates the actor's linked Persona unit, creating it (side 2) if needed.
        Utils.SigScan("48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 20 48 89 CD 48 63 F2 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B 9D 70 0C 00 00", "native battle actor Persona update", address =>
        {
            _nativeUpdateBattlePersona = hooks.CreateWrapper<NativeUpdateBattlePersonaDelegate>(address, out _);
        });

        // Moves the equipped Persona to stock slot 0.
        Utils.SigScan("48 89 5C 24 08 57 48 83 EC 20 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 0F B7 3D ?? ?? ?? ?? 66 85 FF 78 0F E8 ?? ?? ?? ?? 0F B7 C8 0F BF C7 3B C1", "native Persona stock reorder", address =>
        {
            _nativeReorderPersonaStock = hooks.CreateWrapper<NativeReorderPersonaStockDelegate>(address, out _);
        });

        Utils.SigScan("40 53 48 83 EC 20 48 8B D9 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 66 83 7B ?? 00", "Target Picker", address =>
        {
            _targetHook = hooks.CreateHook<TargetDelegate>(OnTarget, address).Activate();
        });

        // The turn and menu hooks are only created once we know Battle Controls
        // isn't relaying them (see OnModLoaderInitialized).
        Utils.SigScan("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC 60 48 8B 05 ?? ?? ?? ?? 48 31 E0 48 89 44 24 ?? 48 89 CB", "Battle Turn Init", address =>
        {
            _turnAddress = address;
        });

        Utils.SigScan("40 53 57 48 83 EC 48 48 8B D9 8B FA 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 44 0F B7 53 ??", "Battle Menu Input", address =>
        {
            _menuAddress = address;
        });
    }

    private void OnModLoaderInitialized()
    {
        try
        {
            AttachInputLibrary();
            ResolveBattleControlsPersonaInterop();
            _personaInteropResolved = true;

            // The SigScan mod is a dependency, so its handler for this event ran
            // first and every scan callback above has already fired.
            // Battle Controls can only link while it is constructing, which is
            // also before this event. If it didn't, Assist owns its own hooks.
            if (Interlocked.CompareExchange(ref _hookOwner, (int)HookOwner.Assist, (int)HookOwner.Undecided) == (int)HookOwner.Undecided)
            {
                if (IsModActive(_modLoader, BattleControlsModId))
                {
                    Utils.LogDebug("Battle Controls loaded before Assist, so both mods keep their own battle hooks.");
                }

                CreateOwnBattleHooks();
            }
            else
            {
                Utils.LogDebug("Battle Controls owns the shared battle hooks.");
            }

            EnableIfReady();
        }
        catch (Exception ex)
        {
            _enabled = false;
            Utils.LogError("Mod-loader initialization failed", ex);
        }
    }

    private void CreateOwnBattleHooks()
    {
        if (_hooks == null || _turnAddress == 0 || _menuAddress == 0)
        {
            Utils.LogError("Battle turn or menu functions were not found, so Assist is off.");
            return;
        }

        _turnHook = _hooks.CreateHook<TurnDelegate>(OnTurn, _turnAddress).Activate();
        _menuHook = _hooks.CreateHook<MenuDelegate>(OnMenu, _menuAddress).Activate();
    }

    private void EnableIfReady()
    {
        bool nativeReady = _equippedPersonaSlot != 0 && _personaStock != 0 && _analysisTable != 0 && _unitTblPointer != 0 && _skillDataPointer != 0 &&
            _applyAffinity != null && _skillUsable != null && _skillDamageType != null && _playSoundEffect != null &&
            _targetHook != null && _analyzedEnemies != 0 && _nativeEquipPersona != null &&
            _nativeUpdateBattlePersona != null && _nativeReorderPersonaStock != null;

        if (_analyzedEnemies != _analyzedEnemiesCheck)
        {
            Utils.LogError("The analyzed enemy list was found at two different places, so Assist is off.");
            return;
        }

        bool battleHooksReady = (HookOwner)Volatile.Read(ref _hookOwner) == HookOwner.BattleControls ||
            (_turnHook != null && _menuHook != null);

        if (!nativeReady || !battleHooksReady)
        {
            Utils.LogError("Some game functions were not found, so Assist is off.");
            return;
        }

        // These are static globals inside P3P.exe; once mapped they stay mapped,
        // so later reads go straight to memory.
        if (!Utils.IsReadable(_equippedPersonaSlot, 2) || !Utils.IsReadable(_personaStock, PersonaCount * PersonaSize) ||
            !Utils.IsReadable(_analysisTable, AnalysisElementCount * sizeof(short)) || !Utils.IsReadable(_unitTblPointer, (nuint)IntPtr.Size) ||
            !Utils.IsReadable(_skillDataPointer, (nuint)IntPtr.Size) || !Utils.IsReadable(_analyzedEnemies, AnalyzedEnemyBytes))
        {
            Utils.LogError("Persona and Analyze data cannot be read, so Assist is off.");
            return;
        }

        _enabled = true;
        Utils.LogDebug("Assist is ready.");
    }

    private void AttachInputLibrary()
    {
        if (_modLoader == null || _input != null)
        {
            return;
        }

        if (_modLoader.GetController<IInputHook>()?.TryGetTarget(out var input) == true)
        {
            _input = input;
            _input.OnInput += OnInput;
            Utils.LogDebug("Input Library attached.");
        }
        else
        {
            Utils.LogWarning("Input Library is not ready.");
        }
    }

    internal bool AttachBattleControlsHost()
    {
        if (Interlocked.CompareExchange(ref _hookOwner, (int)HookOwner.BattleControls, (int)HookOwner.Undecided) != (int)HookOwner.Undecided &&
            (HookOwner)Volatile.Read(ref _hookOwner) != HookOwner.BattleControls)
        {
            Utils.LogWarning("Battle Controls linked too late, so Assist kept its own hooks.");
            return false;
        }

        ResolveBattleControlsPersonaInterop();
        return true;
    }

    private bool HostedByBattleControls => (HookOwner)Volatile.Read(ref _hookOwner) == HookOwner.BattleControls;

    internal void HostedTurnInitialized(nint task, nint action)
    {
        if (!HostedByBattleControls)
        {
            return;
        }

        try
        {
            CaptureTurnContext(task, action);
        }
        catch (Exception ex)
        {
            HandleHookException("Battle Controls turn relay", ex);
        }
    }

    internal int HostedPreMenu(nint menu, int flags)
    {
        if (!HostedByBattleControls)
        {
            return -1;
        }

        try
        {
            return PreMenuCore(menu);
        }
        catch (Exception ex)
        {
            HandleHookException("Battle Controls pre-menu relay", ex);
            return -1;
        }
    }

    internal ushort HostedPostMenu(nint menu, int flags, ushort nativeResult)
    {
        if (!HostedByBattleControls)
        {
            return nativeResult;
        }

        try
        {
            return PostMenuCore(menu, nativeResult);
        }
        catch (Exception ex)
        {
            HandleHookException("Battle Controls post-menu relay", ex);
            return nativeResult;
        }
    }

    private void OnTurn(nint task, nint action)
    {
        _turnHook!.OriginalFunction(task, action);

        try
        {
            CaptureTurnContext(task, action);
        }
        catch (Exception ex)
        {
            HandleHookException("Turn hook", ex);
        }
    }

    private void CaptureTurnContext(nint task, nint action)
    {
        int generation = Interlocked.Increment(ref _turnGeneration);
        ResetAssistState();
        Volatile.Write(ref _rbPending, 0);
        Volatile.Write(ref _activeMenu, 0);

        _action = 0;
        _btlInfo = 0;
        _mainMenu = 0;
        _skillMenu = 0;
        _rejectedMenuSuppressionUntil = 0;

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

    // Input Library may call this off the game thread, so it only leaves a
    // request for the next main-menu frame to pick up.
    private void OnInput(int input, bool risingEdge, bool keyboard)
    {
        try
        {
            ref int last = ref keyboard ? ref _keyboardInput : ref _controllerInput;
            int pressed = input & ~last;
            last = input;

            if (!_enabled || (pressed & InputRB) == 0 || CurrentPhase != AssistPhase.Idle)
            {
                return;
            }

            nint mainMenu = _mainMenu;
            if (mainMenu == 0 || Volatile.Read(ref _activeMenu) != mainMenu ||
                Environment.TickCount64 - Volatile.Read(ref _lastMainMenuPoll) > InputContextLifetimeMs ||
                Environment.TickCount64 <= Volatile.Read(ref _rejectedMenuSuppressionUntil))
            {
                return;
            }

            Volatile.Write(ref _rbPending, 1);
        }
        catch (Exception ex)
        {
            Utils.LogError("Input handling failed", ex);
        }
    }

    private long _lastMainMenuPoll;

    private ushort OnMenu(nint menu, int flags)
    {
        bool enteredOriginal = false;
        try
        {
            int pre = PreMenuCore(menu);
            if (pre >= 0)
            {
                return (ushort)pre;
            }

            // A queued Input Library RB replaces this frame's native input, so
            // Who's Next can't run alongside Assist.
            if (menu == _mainMenu && CurrentPhase == AssistPhase.Queued)
            {
                return PostMenuCore(menu, MenuNoInput);
            }

            enteredOriginal = true;
            ushort result = _menuHook!.OriginalFunction(menu, flags);
            enteredOriginal = false;
            return PostMenuCore(menu, result);
        }
        catch (Exception ex)
        {
            HandleHookException("Menu hook", ex);
            if (enteredOriginal)
            {
                return MenuNoInput;
            }

            try
            {
                return _menuHook!.OriginalFunction(menu, flags);
            }
            catch (Exception fallbackEx)
            {
                Utils.LogError("Battle menu fallback failed", fallbackEx);
                return MenuNoInput;
            }
        }
    }

    private int PreMenuCore(nint menu)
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

        long now = Environment.TickCount64;
        Volatile.Write(ref _lastMainMenuPoll, now);

        if (Interlocked.Exchange(ref _cancelSoundPending, 0) != 0)
        {
            PlayCancelSoundSafely();
        }

        AssistPhase phase = CurrentPhase;
        if (phase == AssistPhase.Idle)
        {
            if (now <= _rejectedMenuSuppressionUntil)
            {
                Volatile.Write(ref _rbPending, 0);
                return MenuNoInput;
            }

            if (Interlocked.Exchange(ref _rbPending, 0) != 0)
            {
                BeginRequest("Input Library RB");
            }

            return -1;
        }

        if (phase == AssistPhase.OpeningSkills && ++_openingSkillsMainMenuPolls > OpeningSkillsMainMenuPolls)
        {
            Utils.LogWarning("The game stayed on the command menu instead of opening Skills.");
            ResetAssistState();
            return -1;
        }

        return phase == AssistPhase.TargetConfirmed ? CommitConfirmedTarget(menu) : -1;
    }

    private ushort PostMenuCore(nint menu, ushort nativeResult)
    {
        if (!_enabled || menu != _mainMenu || _mainMenu == 0)
        {
            return nativeResult;
        }

        Volatile.Write(ref _lastMainMenuPoll, Environment.TickCount64);

        AssistPhase phase = CurrentPhase;
        if (phase is AssistPhase.SelectingTarget or AssistPhase.TargetConfirmed or AssistPhase.Preparing or AssistPhase.OpeningSkills)
        {
            return nativeResult == MenuWhosNext ? MenuNoInput : nativeResult;
        }

        bool nativeRb = nativeResult == MenuWhosNext;
        if (phase == AssistPhase.Idle)
        {
            if (!nativeRb)
            {
                return nativeResult;
            }

            BeginRequest("native RB/Who's Next");
        }
        else if (!nativeRb && nativeResult != MenuNoInput)
        {
            Utils.LogDebug($"Queued RB gave way to native menu result 0x{nativeResult:X}.");
            ResetAssistState();
            return nativeResult;
        }

        if (!ValidateRequestTurnContext("starting the Analyze target picker"))
        {
            PlayInvalidSoundSafely();
            ResetAssistState();
            return MenuNoInput;
        }

        SetPhase(AssistPhase.SelectingTarget);
        return MenuAnalyze;
    }

    private void BeginRequest(string source)
    {
        Volatile.Write(ref _rbPending, 0);
        _requestTurnGeneration = Volatile.Read(ref _turnGeneration);
        _requestAction = _action;
        _rejectedMenuSuppressionUntil = 0;
        _targetLive = 0;
        _targetData = 0;
        _validatedPlan = null;
        ClearPendingSkill();

        // Only what is equipped right now counts; manual switches earlier in
        // the turn are already reflected here.
        _requestOriginalPersonaId = TryReadEquippedPersonaId(out short startingPersonaId) ? startingPersonaId : (short)-1;
        SetPhase(AssistPhase.Queued);
        Utils.LogDebug($"Assist request from {source} began with equipped Persona ID {_requestOriginalPersonaId}.");
    }

    private void OnTarget(nint state)
    {
        if (state == 0)
        {
            Utils.LogError("The target hook got no controller, so the game call was skipped.");
            ResetAssistState();
            return;
        }

        AssistPhase phase = CurrentPhase;
        bool assistActive = _enabled && phase == AssistPhase.SelectingTarget;
        bool normalAnalyze = _enabled && phase == AssistPhase.Idle;

        // The picker reads and writes this word itself, so direct access is as
        // safe as the native code.
        ushort oldState = assistActive || normalAnalyze ? *(ushort*)(state + PickerResultOffset) : (ushort)0;

        _targetHook!.OriginalFunction(state);

        if (!assistActive && !normalAnalyze)
        {
            return;
        }

        try
        {
            ushort newState = *(ushort*)(state + PickerResultOffset);
            if (oldState != 0 || newState == 0)
            {
                return;
            }

            if (normalAnalyze)
            {
                LogManualAnalyze(state, newState);
                return;
            }

            HandleAssistTargetResult(state, newState);
        }
        catch (Exception ex)
        {
            HandleHookException("Target hook", ex);
            if (assistActive)
            {
                *(ushort*)(state + PickerResultOffset) = PickerCanceled;
                QueueCancelSound();
            }
        }
    }

    private void LogManualAnalyze(nint state, ushort newState)
    {
        if (!Utils.DebugEnabled || newState != PickerConfirmed ||
            !Utils.TryRead(state + PickerTargetOffset, out nint node) ||
            !TryGetEnemyContext(node, out nint enemyLive, out _) ||
            !TryGetEnemyType(enemyLive, out short enemyType))
        {
            return;
        }

        Utils.LogDebug($"Analyze used on enemy type {enemyType} (already analyzed: {IsEnemyAnalyzed(enemyType)}).");
    }

    private void HandleAssistTargetResult(nint state, ushort newState)
    {
        if (CurrentPhase != AssistPhase.SelectingTarget)
        {
            return;
        }

        if (!ValidateRequestTurnContext("target picker returned"))
        {
            if (newState == PickerConfirmed)
            {
                *(ushort*)(state + PickerResultOffset) = PickerCanceled;
                QueueCancelSound();
            }

            ResetAssistState();
            return;
        }

        if (newState == PickerCanceled)
        {
            // The picker already played its own cancel sound.
            Utils.LogDebug("Assist target selection canceled by the player.");
            ResetAssistState();
            return;
        }

        if (newState != PickerConfirmed)
        {
            Utils.LogWarning($"Target result {newState} was not expected, so the game state was kept.");
            ResetAssistState();
            return;
        }

        // From here on the picker result is always rewritten to "canceled", so
        // the game never queues an Analyze for an Assist target.
        if (!Utils.TryRead(state + PickerTargetOffset, out nint targetNode) ||
            !TryGetEnemyContext(targetNode, out nint targetLive, out nint targetData) ||
            !TryGetEnemyType(targetLive, out short enemyType))
        {
            RejectAssistTarget(state, "the confirmed target could not be read");
            return;
        }

        if (_requestOriginalPersonaId > 0 && TryReadEquippedPersonaId(out short personaBeforePlan) &&
            personaBeforePlan != _requestOriginalPersonaId)
        {
            RejectAssistTarget(state, "the Persona changed before the skill plan was checked");
            return;
        }

        if (!IsEnemyAffinityAnalyzed(enemyType))
        {
            RejectAssistTarget(state, $"enemy type {enemyType} isn't fully analyzed");
            return;
        }

        if (!TryBuildAssistPlan(targetLive, targetData, out AssistPlan plan))
        {
            RejectAssistTarget(state, $"analyzed enemy type {enemyType} has no usable weakness skill");
            return;
        }

        *(ushort*)(state + PickerResultOffset) = PickerCanceled;
        _targetLive = targetLive;
        _targetData = targetData;
        _validatedPlan = plan;
        SetPhase(AssistPhase.TargetConfirmed);
        Utils.LogDebug($"Assist accepted enemy type {enemyType}: member {plan.Member}, skill {plan.SkillId}, Persona slot {plan.PersonaSlot}.");
    }

    private void RejectAssistTarget(nint state, string reason)
    {
        *(ushort*)(state + PickerResultOffset) = PickerCanceled;
        _rejectedMenuSuppressionUntil = Environment.TickCount64 + RejectedInputSuppressionMs;
        Utils.LogDebug($"Assist rejected: {reason}.");

        if (_requestOriginalPersonaId > 0 && TryReadEquippedPersonaId(out short currentPersonaId) &&
            currentPersonaId != _requestOriginalPersonaId)
        {
            Utils.LogWarning($"Persona changed during a rejected Assist: {_requestOriginalPersonaId} -> {currentPersonaId}. Assist didn't do this and won't change it back.");
        }

        QueueCancelSound();
        ResetAssistState();
    }

    private void QueueCancelSound() => Interlocked.Exchange(ref _cancelSoundPending, 1);

    // Analyzed, and not an enemy whose affinities the Analyze screen hides.
    private bool IsEnemyAffinityAnalyzed(short enemyType)
    {
        return IsEnemyAnalyzed(enemyType) && TryReadEnemyScanDefinition(enemyType, out byte definition) &&
               (definition & EnemyAffinityHidden) == 0;
    }

    // Set once an Analyze finishes and kept in the save. Cleared when an enemy
    // changes its affinities mid-battle.
    private bool IsEnemyAnalyzed(short enemyType)
    {
        if (enemyType < 0 || enemyType >= AnalyzedEnemyBytes * 8)
        {
            return false;
        }

        uint bits = *(uint*)(_analyzedEnemies + (enemyType >> 5) * sizeof(uint));
        return (bits & (1u << (enemyType & 31))) != 0;
    }

    private bool TryReadEnemyScanDefinition(short enemyType, out byte definition)
    {
        definition = 0xFF;
        if (_unitTblPointer == 0 || enemyType < 0 || enemyType >= EnemyStatsCount)
        {
            return false;
        }

        nint unitTbl = *(nint*)_unitTblPointer;
        return unitTbl != 0 && Utils.TryRead(unitTbl + enemyType * EnemyStatsRecordSize + EnemyStatsScanOffset, out definition);
    }

    private int CommitConfirmedTarget(nint menu)
    {
        if (!ValidateRequestTurnContext("committing the validated target"))
        {
            QueueCancelSound();
            ResetAssistState();
            return MenuNoInput;
        }

        if (!TryGetEnemyType(_targetLive, out short enemyType) || !IsEnemyAffinityAnalyzed(enemyType) ||
            !TryValidateCapturedEnemyContext(_targetLive, _targetData) || _validatedPlan is not AssistPlan plan)
        {
            QueueCancelSound();
            ResetAssistState();
            return MenuNoInput;
        }

        if (!Utils.TryRead(menu + MenuSelectedOffset, out short previousCommand) ||
            !Utils.TryWrite(menu + MenuSelectedOffset, CommandSkill))
        {
            Utils.LogError("The command menu cannot be changed, so the request was canceled.");
            QueueCancelSound();
            ResetAssistState();
            return MenuNoInput;
        }

        SetPhase(AssistPhase.Preparing);
        if (!CommitAssistPlan(plan))
        {
            *(short*)(menu + MenuSelectedOffset) = previousCommand;
            QueueCancelSound();
            ResetAssistState();
            return MenuNoInput;
        }

        // Nothing past this point can still decline: Skills always opens.
        SetPhase(AssistPhase.OpeningSkills);
        return MenuConfirm;
    }

    private bool TryReadEquippedPersonaId(out short personaId)
    {
        personaId = -1;
        if (_equippedPersonaSlot == 0 || _personaStock == 0)
        {
            return false;
        }

        short slot = EquippedSlot;
        if (!IsPersonaSlotUsed(slot))
        {
            return false;
        }

        personaId = PersonaIdAt(slot);
        return true;
    }

    private short EquippedSlot => *(short*)_equippedPersonaSlot;

    private short PersonaIdAt(int slot) => *(short*)(_personaStock + slot * PersonaSize + PersonaIdOffset);

    private ReadOnlySpan<short> PersonaSkillsAt(int slot) =>
        new((void*)(_personaStock + slot * PersonaSize + PersonaSkillsOffset), SkillList.Capacity);

    private bool IsPersonaSlotUsed(int slot)
    {
        if ((uint)slot >= PersonaCount || _personaStock == 0)
        {
            return false;
        }

        nint entry = _personaStock + slot * PersonaSize;
        return (*(byte*)entry & 1) != 0 && *(short*)(entry + PersonaIdOffset) > 0;
    }

    private bool TryBuildAssistPlan(nint targetLive, nint targetData, out AssistPlan plan)
    {
        plan = default;
        if (!TryGetActorContext(out _, out nint actorData, out short member) ||
            !TryValidateCapturedEnemyContext(targetLive, targetData))
        {
            Utils.LogWarning("Actor or selected target changed while checking skills.");
            return false;
        }

        if (!TryReadSkillData())
        {
            Utils.LogWarning("The skill data table isn't loaded.");
            return false;
        }

        // Read once per request instead of once per evaluated skill.
        new ReadOnlySpan<short>((void*)_analysisTable, AnalysisElementCount).CopyTo(_analysisTypes);

        if (IsProtagonistMember(member))
        {
            return TryBuildProtagonistPlan(member, actorData, targetData, out plan);
        }

        if (member >= 2 && member <= 10)
        {
            return TryBuildPartyMemberPlan(member, actorData, targetData, out plan);
        }

        Utils.LogWarning($"Member {member} is not a valid battle actor.");
        return false;
    }

    private bool TryBuildPartyMemberPlan(short member, nint actorData, nint targetData, out AssistPlan plan)
    {
        plan = default;
        Span<short> list = stackalloc short[SkillList.Capacity];
        if (!TryReadNativeSkillList(list, out int count) || count == 0)
        {
            Utils.LogDebug($"Member {member} has no readable native skill list.");
            return false;
        }

        for (int row = 0; row < count; row++)
        {
            short skill = list[row];
            if (!IsBattleSkill(skill))
            {
                continue;
            }

            if (!TryEvaluateWeakSkill(actorData, targetData, skill, out bool weak))
            {
                return false;
            }

            if (weak)
            {
                plan = new AssistPlan(member, skill, row, -1, 0, -1, 0);
                return true;
            }
        }

        Utils.LogDebug($"No usable weakness skill for party member {member}.");
        return false;
    }

    private bool TryBuildProtagonistPlan(short member, nint actorData, nint targetData, out AssistPlan plan)
    {
        plan = default;
        short currentSlot = EquippedSlot;
        if (!IsPersonaSlotUsed(currentSlot))
        {
            return false;
        }

        short originalPersonaId = PersonaIdAt(currentSlot);
        Span<short> nativeList = stackalloc short[SkillList.Capacity];
        if (!TryReadNativeSkillList(nativeList, out int nativeCount))
        {
            return false;
        }

        // The equipped Persona is checked first, so Assist never switches when
        // the current one already has a usable weakness skill.
        int passes = CanAssistSwitchPersona(out _) ? PersonaCount : 1;
        for (int pass = 0; pass < passes; pass++)
        {
            int slot = (currentSlot + pass) % PersonaCount;
            if (!IsPersonaSlotUsed(slot))
            {
                continue;
            }

            ReadOnlySpan<short> skills = PersonaSkillsAt(slot);
            for (int i = 0; i < skills.Length; i++)
            {
                short skill = skills[i];
                if (!IsBattleSkill(skill))
                {
                    continue;
                }

                int row = -1;
                if (slot == currentSlot)
                {
                    row = SkillList.IndexOf(nativeList, nativeCount, skill);
                    if (row < 0)
                    {
                        continue;
                    }
                }

                if (!TryEvaluateWeakSkill(actorData, targetData, skill, out bool weak))
                {
                    return false;
                }

                if (weak)
                {
                    plan = new AssistPlan(member, skill, row, slot, PersonaIdAt(slot), currentSlot, originalPersonaId);
                    return true;
                }
            }
        }

        Utils.LogDebug(passes == 1
            ? "No usable weakness skill on the equipped Persona, and switching isn't available."
            : "No usable weakness skill on any Persona.");
        return false;
    }

    private bool CommitAssistPlan(AssistPlan plan)
    {
        if (!TryGetActorContext(out nint actorLive, out _, out short member) || member != plan.Member)
        {
            Utils.LogWarning("Acting party member changed before Assist could commit.");
            return false;
        }

        Span<short> nativeList = stackalloc short[SkillList.Capacity];
        if (!TryReadNativeSkillList(nativeList, out int nativeCount) || !TryReadSkillData())
        {
            return false;
        }

        if (!IsProtagonistMember(member))
        {
            if (plan.Row < 0 || plan.Row >= nativeCount || nativeList[plan.Row] != plan.SkillId)
            {
                return false;
            }

            Volatile.Write(ref _pendingSkillRow, plan.Row);
            Utils.LogDebug($"Assist selected skill {plan.SkillId}, row {plan.Row} for party member {member}.");
            return true;
        }

        short equippedSlot = EquippedSlot;
        if (equippedSlot != plan.OriginalSlot || !IsPersonaSlotUsed(equippedSlot) || PersonaIdAt(equippedSlot) != plan.OriginalPersonaId ||
            !IsPersonaSlotUsed(plan.PersonaSlot) || PersonaIdAt(plan.PersonaSlot) != plan.PersonaId ||
            PersonaSkillsAt(plan.PersonaSlot).IndexOf(plan.SkillId) < 0)
        {
            Utils.LogWarning("The Persona stock changed after Assist checked the weakness.");
            return false;
        }

        if (plan.PersonaSlot == equippedSlot)
        {
            int row = SkillList.IndexOf(nativeList, nativeCount, plan.SkillId);
            if (row < 0)
            {
                return false;
            }

            Volatile.Write(ref _pendingSkillRow, row);
            Utils.LogDebug($"Assist selected equipped Persona skill {plan.SkillId}, row {row} without switching.");
            return true;
        }

        // Everything that could fail is checked before the first native call.
        if (!TryPrepareSwitchedSkillList(equippedSlot, plan, nativeList, nativeCount) ||
            !Utils.IsWritable(_btlInfo + SkillListOffset, (SkillList.Capacity + 1) * sizeof(short)) ||
            !Utils.IsWritable(_action + ActionFlagsOffset, sizeof(ushort)) ||
            !CanAssistSwitchPersona(out bool battleControlsActive))
        {
            Utils.LogDebug("The Persona switch can't be prepared safely, so nothing was changed.");
            return false;
        }

        switch (TryCommitNativePersonaSwitch(actorLive, plan, battleControlsActive))
        {
            case SwitchOutcome.NotChanged:
                return false;
            case SwitchOutcome.ChangedUnexpectedly:
                Utils.LogError("The native Persona switch didn't land on the planned Persona; Skills won't open.");
                return false;
        }

        Volatile.Write(ref _pendingSkillId, plan.SkillId);
        Volatile.Write(ref _pendingPersonaId, plan.PersonaId);

        if (!WriteSwitchedSkillList())
        {
            Utils.LogError("The new Persona's skill list couldn't be written.");
        }

        Utils.LogDebug($"Switched to Persona ID {plan.PersonaId}; wrote {_pendingSkillCount} skills before opening skill {plan.SkillId}.");
        return true;
    }

    // Assist rebuilds the battle skill list for the new Persona only if the same
    // rule reproduces the game's own list for the equipped Persona.
    private bool TryPrepareSwitchedSkillList(int equippedSlot, AssistPlan plan, ReadOnlySpan<short> nativeList, int nativeCount)
    {
        Span<short> rebuilt = stackalloc short[SkillList.Capacity];
        int rebuiltCount = BuildBattleSkillList(equippedSlot, rebuilt);
        if (!SkillList.Matches(rebuilt, rebuiltCount, nativeList, nativeCount))
        {
            Utils.LogWarning($"The game's skill list ({SkillList.Describe(nativeList, nativeCount)}) doesn't match the equipped Persona's skills ({SkillList.Describe(rebuilt, rebuiltCount)}), so Assist won't switch Personas.");
            return false;
        }

        _pendingSkillCount = BuildBattleSkillList(plan.PersonaSlot, _pendingSkills);
        return SkillList.IndexOf(_pendingSkills, _pendingSkillCount, plan.SkillId) >= 0;
    }

    private SwitchOutcome TryCommitNativePersonaSwitch(nint actorLive, AssistPlan plan, bool battleControlsActive)
    {
        if (_nativeEquipPersona == null || _nativeUpdateBattlePersona == null || _nativeReorderPersonaStock == null ||
            !ValidateRequestTurnContext("committing the native Persona switch") ||
            !Utils.TryRead(_action + ActionLiveOffset, out nint liveNow) || liveNow != actorLive ||
            !Utils.TryRead(actorLive + LiveSideOffset, out byte side) || side != 0 ||
            !Utils.TryRead(actorLive + LiveLinkedUnitOffset, out nint linkedUnit))
        {
            Utils.LogWarning("Native Persona switch canceled: the acting protagonist changed.");
            return SwitchOutcome.NotChanged;
        }

        // The actor Persona update creates the linked unit lazily with side 2.
        if (linkedUnit != 0 && (!Utils.TryRead(linkedUnit + LiveSideOffset, out byte linkedSide) || linkedSide != LinkedPersonaUnitSide))
        {
            Utils.LogWarning("Native Persona switch canceled: the linked unit isn't a Persona.");
            return SwitchOutcome.NotChanged;
        }

        // Same order as the game's battle Persona-switch action:
        // equip by ID, update the battle actor, then move it to slot 0.
        try
        {
            _nativeEquipPersona((ushort)plan.PersonaId);

            short slotAfterEquip = EquippedSlot;
            if (slotAfterEquip == plan.OriginalSlot && PersonaIdAt(slotAfterEquip) == plan.OriginalPersonaId)
            {
                Utils.LogError("Native Persona equip didn't change the equipped slot.");
                return SwitchOutcome.NotChanged;
            }

            if (!IsPersonaSlotUsed(slotAfterEquip))
            {
                Utils.LogError($"Native Persona equip left an invalid slot {slotAfterEquip}.");
                ConsumePersonaSwitch(battleControlsActive);
                return SwitchOutcome.ChangedUnexpectedly;
            }

            short equippedId = PersonaIdAt(slotAfterEquip);
            _nativeUpdateBattlePersona(actorLive, (uint)(ushort)equippedId);
            _nativeReorderPersonaStock();
            ConsumePersonaSwitch(battleControlsActive);

            if (EquippedSlot != 0 || PersonaIdAt(0) != plan.PersonaId)
            {
                return SwitchOutcome.ChangedUnexpectedly;
            }

            if (!Utils.TryRead(actorLive + LiveLinkedUnitOffset, out nint updatedUnit) || updatedUnit == 0 ||
                !Utils.TryRead(updatedUnit + LiveMemberOffset, out short unitPersonaId) || unitPersonaId != plan.PersonaId)
            {
                Utils.LogWarning("The battle actor's Persona unit didn't report the new Persona; keeping the switch.");
            }

            return SwitchOutcome.Committed;
        }
        catch (Exception ex)
        {
            Utils.LogError("Native Persona switch failed", ex);
            bool changed = !TryReadEquippedPersonaId(out short current) || current != plan.OriginalPersonaId;
            if (changed)
            {
                ConsumePersonaSwitch(battleControlsActive);
            }

            return changed ? SwitchOutcome.ChangedUnexpectedly : SwitchOutcome.NotChanged;
        }
    }

    private void ConsumePersonaSwitch(bool battleControlsActive)
    {
        if (!Utils.TryRead(_action + ActionFlagsOffset, out ushort flags) ||
            !Utils.TryWrite(_action + ActionFlagsOffset, (ushort)(flags & ~PersonaSwitchPermission)))
        {
            Utils.LogWarning("The Persona switch happened, but the turn's switch flag could not be cleared.");
        }

        if (!battleControlsActive || _battleControlsCommitNativeSwitch == null)
        {
            return;
        }

        try
        {
            _battleControlsCommitNativeSwitch();
        }
        catch (Exception ex)
        {
            Utils.LogError("Could not tell Battle Controls about the Persona switch", ex);
        }
    }

    private bool TryEvaluateWeakSkill(nint actorData, nint targetData, short skill, out bool weak)
    {
        weak = false;

        try
        {
            // Nonzero means the skill can't be used right now (SP/HP cost etc).
            if (_skillUsable!(actorData, (ushort)skill) != 0)
            {
                return true;
            }

            short damageType = _skillDamageType!(actorData, (ushort)skill);
            if (Array.IndexOf(_analysisTypes, damageType) < 0)
            {
                return true;
            }

            weak = (_applyAffinity!(targetData, damageType) & Weak) != 0;
            return true;
        }
        catch (Exception ex)
        {
            Utils.LogError($"Weakness check for skill {skill} failed", ex);
            return false;
        }
    }

    private void ApplyPendingSkillSelection(nint menu)
    {
        int row = Volatile.Read(ref _pendingSkillRow);
        int skillId = Volatile.Read(ref _pendingSkillId);
        if (row < 0 && skillId < 0)
        {
            return;
        }

        if (!ValidateRequestTurnContext("applying the Skill-menu cursor"))
        {
            ResetAssistState();
            return;
        }

        if (skillId >= 0)
        {
            if (EquippedSlot != 0 || PersonaIdAt(0) != Volatile.Read(ref _pendingPersonaId))
            {
                Utils.LogWarning("Persona changed before the Skill menu opened.");
                ResetAssistState();
                return;
            }

            Span<short> list = stackalloc short[SkillList.Capacity];
            if (!TryReadNativeSkillList(list, out int listCount) ||
                (row = SkillList.IndexOf(list, listCount, (short)skillId)) < 0)
            {
                Utils.LogWarning($"The Skill menu doesn't list skill {skillId} after switching.");
                ResetAssistState();
                return;
            }
        }

        if (!SetSkillCursor(menu, row))
        {
            Utils.LogWarning($"Skill row {row} can't be selected.");
            ResetAssistState();
            return;
        }

        Utils.LogDebug($"Skill cursor moved to weak row {row}.");
        ResetAssistState();
    }

    // Same rule as the game's own set-cursor routine: rows on the first page
    // keep the top at 0, later rows sit one below the top unless that would
    // scroll past the last page. Reads the page size, so longer pages work too.
    private static bool SetSkillCursor(nint menu, int row)
    {
        if (!Utils.IsWritable(menu + MenuTopOffset, MenuNumOptionsOffset + sizeof(short) - MenuTopOffset))
        {
            return false;
        }

        int page = *(short*)(menu + MenuPageSizeOffset);
        int count = *(short*)(menu + MenuNumOptionsOffset);
        if (row < 0 || row >= count || page <= 0)
        {
            return false;
        }

        int top = row < page ? 0 : Math.Min(row - 1, count - page);
        *(short*)(menu + MenuTopOffset) = (short)top;
        *(short*)(menu + MenuSelectedOffset) = (short)row;
        return true;
    }

    // Opening Skills resets the Skill menu and takes its row count from this
    // count, so the new Persona's list shows on the first open.
    private bool WriteSwitchedSkillList()
    {
        int count = _pendingSkillCount;
        nint list = _btlInfo + SkillListOffset;
        if (count <= 0 || count > SkillList.Capacity || !Utils.IsWritable(list, (SkillList.Capacity + 1) * sizeof(short)))
        {
            return false;
        }

        _pendingSkills.AsSpan().CopyTo(new Span<short>((void*)list, SkillList.Capacity));
        *(short*)(_btlInfo + SkillCountOffset) = (short)count;
        return true;
    }

    private bool TryReadNativeSkillList(Span<short> list, out int count)
    {
        count = 0;
        if (_btlInfo == 0 || !Utils.IsReadable(_btlInfo + SkillListOffset, (SkillList.Capacity + 1) * sizeof(short)))
        {
            return false;
        }

        short nativeCount = *(short*)(_btlInfo + SkillCountOffset);
        if (nativeCount < 0 || nativeCount > SkillList.Capacity)
        {
            return false;
        }

        new ReadOnlySpan<short>((void*)(_btlInfo + SkillListOffset), SkillList.Capacity).CopyTo(list);
        count = nativeCount;
        return true;
    }

    private bool TryGetActorContext(out nint actorLive, out nint actorData, out short member)
    {
        actorLive = 0;
        actorData = 0;
        member = 0;

        return ValidateCurrentTurnContext("actor lookup") &&
               Utils.TryRead(_action + ActionLiveOffset, out actorLive) && actorLive != 0 &&
               Utils.TryRead(actorLive + LiveSideOffset, out byte side) && side == 0 &&
               Utils.TryRead(actorLive + LiveMemberOffset, out member) &&
               Utils.TryRead(actorLive + LiveDataOffset, out actorData) && actorData != 0 &&
               Utils.IsReadable(actorData, 0x20);
    }

    private static bool TryGetEnemyType(nint enemyLive, out short enemyType)
    {
        enemyType = -1;
        return enemyLive != 0 && Utils.TryRead(enemyLive + LiveMemberOffset, out enemyType) && enemyType >= 0;
    }

    private static bool TryGetEnemyContext(nint node, out nint live, out nint data)
    {
        live = 0;
        data = 0;

        return node != 0 &&
               Utils.TryRead(node + TargetNodeLiveOffset, out live) && live != 0 &&
               Utils.TryRead(live + LiveSideOffset, out byte side) && side != 0 &&
               Utils.TryRead(live + LiveDataOffset, out data) && data != 0 &&
               Utils.IsReadable(data, 0x20);
    }

    private static bool TryValidateCapturedEnemyContext(nint live, nint expectedData)
    {
        return live != 0 && expectedData != 0 &&
               Utils.TryRead(live + LiveSideOffset, out byte side) && side != 0 &&
               Utils.TryRead(live + LiveDataOffset, out nint currentData) && currentData == expectedData &&
               Utils.IsReadable(expectedData, 0x20);
    }

    private bool ValidateRequestTurnContext(string stage)
    {
        if (_requestTurnGeneration != Volatile.Read(ref _turnGeneration) || _requestAction == 0 || _requestAction != _action)
        {
            Utils.LogWarning($"Old Assist request dropped at {stage}.");
            return false;
        }

        return ValidateCurrentTurnContext(stage);
    }

    private bool ValidateCurrentTurnContext(string stage)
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

    private bool CanAssistSwitchPersona(out bool battleControlsActive)
    {
        bool allowed = GetSharedPersonaSwitchPermission(out battleControlsActive);
        if (!allowed || !battleControlsActive || _battleControlsCommitNativeSwitch != null)
        {
            return allowed;
        }

        if (!_warnedBattleControlsSwitch)
        {
            _warnedBattleControlsSwitch = true;
            Utils.LogWarning("This P3R Battle Controls build can't be told about Assist's Persona switches, so Assist only uses the equipped Persona.");
        }

        return false;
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
            Utils.LogError("Could not read Battle Controls Persona switching state", ex);
        }

        return _action != 0 && Utils.TryRead(_action + ActionFlagsOffset, out ushort flags) && (flags & PersonaSwitchPermission) != 0;
    }

    private void ResolveBattleControlsPersonaInterop()
    {
        if (_personaInteropResolved)
        {
            return;
        }

        try
        {
            Assembly? assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x =>
                string.Equals(x.GetName().Name, BattleControlsAssemblyName, StringComparison.OrdinalIgnoreCase));
            if (assembly == null)
            {
                return;
            }

            _personaInteropResolved = true;
            Type? type = assembly.GetType(BattleControlsPersonaInteropTypeName, throwOnError: false, ignoreCase: false);
            MethodInfo? installedGetter = type?.GetProperty("Installed", BindingFlags.Public | BindingFlags.Static)?.GetGetMethod();
            MethodInfo? canSwitchGetter = type?.GetProperty("CanSwitch", BindingFlags.Public | BindingFlags.Static)?.GetGetMethod();
            if (installedGetter == null || canSwitchGetter == null)
            {
                return;
            }

            _battleControlsInstalled = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), installedGetter);
            _battleControlsCanSwitch = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), canSwitchGetter);
            MethodInfo? commitMethod = type!.GetMethod("NotifyNativeSwitch", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
            if (commitMethod != null)
            {
                _battleControlsCommitNativeSwitch = (Action)Delegate.CreateDelegate(typeof(Action), commitMethod);
            }

            Utils.LogDebug($"Battle Controls Persona link is ready (native switch notify: {_battleControlsCommitNativeSwitch != null}).");
        }
        catch (Exception ex)
        {
            Utils.LogError("Could not connect to Battle Controls Persona switching", ex);
        }
    }

    private void PlayCancelSoundSafely() => InvokeSoundSafely(0, 0, 0, 2, "cancel");

    private void PlayInvalidSoundSafely() => InvokeSoundSafely(0, 0, 0, 8, "invalid");

    private void InvokeSoundSafely(short param1, short param2, short param3, short param4, string description)
    {
        if (_playSoundEffect == null)
        {
            return;
        }

        try
        {
            _playSoundEffect(param1, param2, param3, param4);
        }
        catch (Exception ex)
        {
            Utils.LogError($"PlaySoundEffect {description}", ex);
        }
    }

    private void ExpireRequestIfNeeded()
    {
        AssistPhase phase = CurrentPhase;
        int limit = phase switch
        {
            AssistPhase.Queued => QueuedTimeoutMs,
            AssistPhase.OpeningSkills => OpeningSkillsTimeoutMs,
            _ => 0
        };

        // The picker phases end through OnTarget or a new turn, never a clock.
        if (limit == 0 || Environment.TickCount64 - _phaseStartedAt <= limit)
        {
            return;
        }

        Utils.LogWarning($"Assist request timed out in {phase}.");
        ResetAssistState();
    }

    private void HandleHookException(string stage, Exception ex)
    {
        Utils.LogError($"{stage} failed", ex);
        ResetAssistState();
    }

    private AssistPhase CurrentPhase => (AssistPhase)Volatile.Read(ref _phase);

    private void SetPhase(AssistPhase phase)
    {
        _phaseStartedAt = Environment.TickCount64;
        _openingSkillsMainMenuPolls = 0;
        Volatile.Write(ref _phase, (int)phase);
    }

    private void ClearPendingSkill()
    {
        Volatile.Write(ref _pendingSkillRow, -1);
        Volatile.Write(ref _pendingSkillId, -1);
        Volatile.Write(ref _pendingPersonaId, -1);
        _pendingSkillCount = 0;
    }

    // Reset never equips anything.
    private void ResetAssistState()
    {
        Volatile.Write(ref _phase, (int)AssistPhase.Idle);
        _targetLive = 0;
        _targetData = 0;
        _validatedPlan = null;
        _requestOriginalPersonaId = -1;
        _requestAction = 0;
        _requestTurnGeneration = 0;
        ClearPendingSkill();
    }

    private bool TryReadSkillData()
    {
        _skillData = *(nint*)_skillDataPointer;
        return _skillData != 0 && Utils.IsReadable(_skillData, PassiveSkillStart * SkillDataSize);
    }

    // The test the game uses for skills shown in the battle Skill menu. Passives
    // start at 0x1D0 and must never be listed: choosing one softlocks the battle.
    private bool IsBattleSkill(short skill)
    {
        return skill > 0 && skill < PassiveSkillStart &&
               (*(byte*)(_skillData + skill * SkillDataSize + SkillBattleFlagsOffset) & SkillBattleUsable) != 0;
    }

    // Persona skills in stock order, battle skills only, zero-filled.
    private int BuildBattleSkillList(int slot, Span<short> list)
    {
        ReadOnlySpan<short> skills = PersonaSkillsAt(slot);
        int count = 0;
        for (int i = 0; i < skills.Length; i++)
        {
            if (IsBattleSkill(skills[i]))
            {
                list[count++] = skills[i];
            }
        }

        list.Slice(count).Clear();
        return count;
    }

    private static bool IsProtagonistMember(short member) => member == MaleProtagonist || member == FemaleProtagonist;

    private static bool IsModActive(IModLoader? loader, string modId)
    {
        try
        {
            return loader != null && loader.GetActiveMods().Any(x => string.Equals(x.Generic.ModId, modId, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            Utils.LogWarning($"Could not check {modId}: {ex.Message}");
            return false;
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

    [Function(CallingConventions.Microsoft)]
    private delegate long NativeEquipPersonaDelegate(ushort personaId);

    [Function(CallingConventions.Microsoft)]
    private delegate void NativeUpdateBattlePersonaDelegate(nint actorLive, uint personaId);

    [Function(CallingConventions.Microsoft)]
    private delegate void NativeReorderPersonaStockDelegate();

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
