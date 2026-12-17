using Nexus.Desktop.Services;

internal static class VirtualCameraServiceTests
{
    private sealed class FakeVirtualCameraEnvironment : IVirtualCameraEnvironment
    {
        public int OsBuild { get; set; } = 26300;
        public string? DllPath { get; set; } = @"C:\Program Files\Nexus\VirtualCamera\Nexus.VirtualCamera.dll";
        public string? ControlExePath { get; set; } = @"C:\Program Files\Nexus\VirtualCamera\Nexus.VirtualCamera.Control.exe";
        public bool RegisteredLm { get; set; }
        public bool RegisteredCu { get; set; }
        public bool DiagnosticMode { get; set; }
        public int RegisterCalls { get; private set; }
        public int UnregisterCalls { get; private set; }
        public int ElevatedCalls { get; private set; }
        public bool Elevated { get; set; } = true;
        public bool CancelElevation { get; set; }
        public List<string> ControlCommands { get; } = [];
        public VirtualCameraOperationResult NextRegResult { get; set; } = new(true, "OK");
        public bool FailDiagnosticCall { get; set; }

        public bool IsElevated => Elevated;

        public VirtualCameraOperationResult RunElevatedSetup(string dllPath, string? controlExePath, bool unregister, bool repair = false)
        {
            ElevatedCalls++;
            if (CancelElevation) return new VirtualCameraOperationResult(false, "Administrator approval was cancelled.");
            if (unregister)
            {
                RegisteredLm = false;
                RegisteredCu = false;
                return new VirtualCameraOperationResult(true, "Elevated unregister OK");
            }
            RegisteredLm = true;
            RegisteredCu = false;
            return new VirtualCameraOperationResult(true, repair ? "Elevated repair OK" : "Elevated register OK");
        }

        public int GetOsBuild() => OsBuild;
        public string? FindNativeDllPath() => DllPath;
        public string? FindControlExePath() => ControlExePath;

        public bool IsComRegisteredInHive(bool localMachine, string clsid)
            => localMachine ? RegisteredLm : RegisteredCu;

        public VirtualCameraOperationResult RunRegSvr32(string dllPath, bool unregister)
        {
            if (unregister)
            {
                UnregisterCalls++;
                if (NextRegResult.Succeeded)
                {
                    RegisteredLm = false;
                    RegisteredCu = false;
                }
            }
            else
            {
                RegisterCalls++;
                if (NextRegResult.Succeeded)
                {
                    RegisteredLm = true;
                }
            }
            return NextRegResult;
        }

        public VirtualCameraOperationResult RunControlCommand(string controlExePath, string command)
        {
            ControlCommands.Add(command);
            return new VirtualCameraOperationResult(true, $"Control {command} OK");
        }

        public bool TrySetCrossProcessDiagnosticMode(bool enabled, out string? error)
        {
            if (FailDiagnosticCall)
            {
                error = "Simulated HKLM access denied";
                return false;
            }
            DiagnosticMode = enabled;
            error = null;
            return true;
        }

        public bool TryGetCrossProcessDiagnosticMode(out bool enabled, out string? error)
        {
            enabled = DiagnosticMode;
            error = null;
            return true;
        }
    }

    public static void RunAll(Action<string> pass, Action<bool, string> assert)
    {
        // 1. Unsupported OS boundary (build 21999 vs 22000)
        {
            var env = new FakeVirtualCameraEnvironment { OsBuild = 21999 };
            var service = new VirtualCameraService(env);
            assert(service.CurrentSnapshot.Availability == VirtualCameraAvailability.UnsupportedOs,
                "Build 21999 must be reported as UnsupportedOs");
            assert(!service.CurrentSnapshot.IsPlatformSupported,
                "Build 21999 must not report platform supported");
            assert(!service.SetDiagnosticMode(true).Succeeded,
                "Enabling diagnostic mode on unsupported OS must fail gracefully");
        }

        // 2. Missing native DLL on supported Windows 11
        {
            var env = new FakeVirtualCameraEnvironment { OsBuild = 22000, DllPath = null };
            var service = new VirtualCameraService(env);
            assert(service.CurrentSnapshot.IsPlatformSupported,
                "Build 22000 must report platform supported");
            assert(service.CurrentSnapshot.Availability == VirtualCameraAvailability.ComponentMissing,
                "Missing DLL must be reported as ComponentMissing");
            assert(!service.SetDiagnosticMode(true).Succeeded,
                "Diagnostic mode must fail gracefully when DLL is missing");
        }

        // 3. HKCU-only registration is flagged as incompatible with Frame Server
        {
            var env = new FakeVirtualCameraEnvironment { OsBuild = 26300, RegisteredCu = true, RegisteredLm = false };
            var service = new VirtualCameraService(env);
            assert(service.CurrentSnapshot.Availability == VirtualCameraAvailability.IncompatibleScope,
                "HKCU-only COM registration must be flagged as IncompatibleScope for Frame Server");
        }

        // 4. Registration idempotency, MF lifecycle order, and repair
        {
            var env = new FakeVirtualCameraEnvironment { OsBuild = 26300 };
            var service = new VirtualCameraService(env);
            assert(service.CurrentSnapshot.Availability == VirtualCameraAvailability.NotRegistered,
                "Unregistered installed DLL must report NotRegistered");

            var firstReg = service.RegisterAsync().GetAwaiter().GetResult();
            assert(firstReg.Succeeded && env.RegisterCalls == 1 && env.ControlCommands.Contains("register"),
                "First registration registers COM in HKLM and invokes MF control register");
            assert(service.CurrentSnapshot.Availability == VirtualCameraAvailability.RegisteredStandby,
                "Newly registered camera starts in standby mode");

            var secondReg = service.RegisterAsync().GetAwaiter().GetResult();
            assert(secondReg.Succeeded && env.RegisterCalls == 1, "Repeated registration is idempotent");

            env.ControlCommands.Clear();
            var repair = service.RepairRegistrationAsync().GetAwaiter().GetResult();
            assert(repair.Succeeded && env.ControlCommands.SequenceEqual(["remove", "register"]),
                "Repair removes MF camera before re-registering");

            env.ControlCommands.Clear();
            var unreg = service.UnregisterAsync().GetAwaiter().GetResult();
            assert(unreg.Succeeded && env.ControlCommands.FirstOrDefault() == "remove",
                "Unregister removes MF virtual camera before unregistering COM");
            assert(service.CurrentSnapshot.Availability == VirtualCameraAvailability.NotRegistered,
                "Unregister transitions back to NotRegistered");
        }

        // 5. Cross-process diagnostic feed state transitions & access-denied handling
        {
            var env = new FakeVirtualCameraEnvironment { OsBuild = 26300, RegisteredLm = true };
            var service = new VirtualCameraService(env);
            assert(service.CurrentSnapshot.Availability == VirtualCameraAvailability.RegisteredStandby,
                "HKLM registered camera defaults to RegisteredStandby");
            assert(service.CurrentSnapshot.IsRegisteredInAllUsers,
                "HKLM registration sets IsRegisteredInAllUsers");

            var enable = service.SetDiagnosticMode(true);
            assert(enable.Succeeded && service.CurrentSnapshot.Availability == VirtualCameraAvailability.RegisteredDiagnostic,
                "Enabling diagnostic feed switches state to RegisteredDiagnostic");

            env.FailDiagnosticCall = true;
            var failDisable = service.SetDiagnosticMode(false);
            assert(!failDisable.Succeeded && !string.IsNullOrWhiteSpace(service.CurrentSnapshot.LastError),
                "Cross-process diagnostic failure records actionable error without throwing");

            env.FailDiagnosticCall = false;
            var disable = service.SetDiagnosticMode(false);
            assert(disable.Succeeded && service.CurrentSnapshot.Availability == VirtualCameraAvailability.RegisteredStandby,
                "Disabling diagnostic feed returns to RegisteredStandby");
        }

        // 6. Non-elevated registration & single-prompt repair + UAC cancel handling
        {
            var env = new FakeVirtualCameraEnvironment { OsBuild = 26300, Elevated = false, RegisteredCu = true, RegisteredLm = false };
            var service = new VirtualCameraService(env);
            assert(service.CurrentSnapshot.Availability == VirtualCameraAvailability.IncompatibleScope, "Starts IncompatibleScope");

            env.CancelElevation = true;
            var cancelled = service.RepairRegistrationAsync().GetAwaiter().GetResult();
            assert(!cancelled.Succeeded && cancelled.Message.Contains("cancelled", StringComparison.OrdinalIgnoreCase) && env.ElevatedCalls == 1,
                "Cancelled UAC surfaces message without registering");

            env.CancelElevation = false;
            var repaired = service.RepairRegistrationAsync().GetAwaiter().GetResult();
            assert(repaired.Succeeded && env.ElevatedCalls == 2 && service.CurrentSnapshot.Availability == VirtualCameraAvailability.RegisteredStandby,
                "Single-prompt elevated repair registers HKLM cleanly");
        }

        pass("VirtualCameraService HKLM scope check, MF lifecycle ordering, cross-process diagnostic transitions, and error handling");
    }
}
