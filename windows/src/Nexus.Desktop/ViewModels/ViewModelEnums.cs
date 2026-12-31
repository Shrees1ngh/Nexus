namespace Nexus.Desktop.ViewModels;

public enum ToolsWorkspaceKind
{
    None,
    Webcam,
    ScreenMirror,
    PcDisplay,
    PcRemote
}

public enum NavSection
{
    Home,
    Messages,
    Calls,
    Files,
    Clipboard,
    Tools,
    Workspace,
    Settings
}

public enum SettingsCategory
{
    Appearance,
    General,
    Devices,
    Notifications,
    FilesAndSync,
    StorageAndPrivacy,
    AboutNexus
}

public enum FilesTab
{
    Transfers,
    PhoneStorage,
    Gallery,
    FolderSync
}

public enum WorkspaceSection
{
    Continuity,
    SharedWorkspace,
    CrossDeviceSearch,
    Automation,
    DeviceHealth
}

public enum CallsTab
{
    Recents,
    Contacts
}
