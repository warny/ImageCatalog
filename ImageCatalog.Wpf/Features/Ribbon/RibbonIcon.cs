namespace ImageCatalog.Wpf.Features.Ribbon;

/// <summary>Semantic icons shared by the main window and the people workspace.</summary>
public enum RibbonIcon
{
    Folder, Refresh, Search, People, AddPerson, Identity, Pencil, AddAlias, List, Trash, Check,
    Link, Unlink, Reassign, CreateAndAssociate, Merge, Split, History, Portrait, RemovePortrait,
    Ignore, Restore, Photo, RemovePresence, Index, Detect, Play, Restart, Stop, Regions, Settings
}

/// <summary>Defines monochrome line drawings in a common 24-unit coordinate space.</summary>
internal static class RibbonIconPaths
{
    /// <summary>Returns the drawing for the requested command icon.</summary>
    internal static string For(RibbonIcon icon) => paths[(int)icon];

    private static readonly string[] paths =
    [
        "M2,6 H9 L11,8 H22 L20,20 H2 Z", "M20,9 A8,8 0 1 0 20,16 M20,3 V9 H14",
        "M15,10 A5,5 0 1 1 5,10 A5,5 0 1 1 15,10 M14,14 L21,21",
        "M14,6 A3,3 0 1 1 8,6 A3,3 0 1 1 14,6 M4,21 V18 Q4,13 11,13 Q18,13 18,18 V21 M18,4 Q23,5 21,10 M19,14 Q23,16 23,21",
        "M13,6 A4,4 0 1 1 5,6 A4,4 0 1 1 13,6 M2,21 V18 Q2,13 9,13 H11 M18,12 V22 M13,17 H23",
        "M2,4 H22 V20 H2 Z M6,15 H12 M17,9 H20 M17,14 H20 M12,9 A3,3 0 1 1 6,9 A3,3 0 1 1 12,9",
        "M4,16 L16,4 L21,9 L9,21 L3,22 Z M14,6 L19,11",
        "M3,5 H15 V20 H3 Z M6,3 V7 M12,3 V7 M6,15 H12 M17,13 H23 M20,10 V16",
        "M4,6 H21 M4,12 H21 M4,18 H21",
        "M3,6 H21 M8,6 V3 H16 V6 M6,6 L7,21 H17 L18,6 M10,10 V17 M14,10 V17",
        "M4,12 L9,17 L20,6",
        "M9,14 L15,8 M8,9 L12,5 Q16,1 20,5 Q24,9 20,13 L16,17 M8,8 L4,12 Q0,16 4,20 Q8,24 12,20 L16,16",
        "M8,9 L12,5 Q16,1 20,5 Q24,9 20,13 L16,17 M8,8 L4,12 Q0,16 4,20 Q8,24 12,20 L16,16 M3,3 L6,6 M18,18 L21,21",
        "M3,8 H21 M16,3 L21,8 L16,13 M21,16 H3 M8,11 L3,16 L8,21",
        "M10,6 A3,3 0 1 1 4,6 A3,3 0 1 1 10,6 M20,6 A3,3 0 1 1 14,6 A3,3 0 1 1 20,6 M2,17 Q3,11 10,13 M22,17 Q21,11 14,13 M12,14 V22 M8,18 H16",
        "M4,4 Q12,4 12,12 V21 M20,4 Q12,4 12,12 M7,16 L12,21 L17,16",
        "M12,21 V12 Q12,4 20,4 M12,12 Q12,4 4,4 M4,10 V4 H10 M14,4 H20 V10",
        "M4,9 A9,9 0 1 1 4,16 M4,3 V9 H10 M12,6 V12 L17,15",
        "M3,3 H21 V21 H3 Z M5,19 L11,12 L15,16 L18,13 L21,17 M9,8 H10",
        "M3,3 H21 V21 H3 Z M2,2 L22,22 M5,19 L11,12",
        "M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12 M6,6 L18,18",
        "M4,5 V12 H11 M4,12 Q7,4 15,6 Q22,8 20,15 Q18,21 10,21",
        "M2,6 H7 L9,3 H15 L17,6 H22 V21 H2 Z M16,13 A4,4 0 1 1 8,13 A4,4 0 1 1 16,13",
        "M5,2 H15 L20,7 V22 H5 Z M15,2 V7 H20 M9,11 L16,18 M16,11 L9,18",
        "M3,5 H15 M3,12 H12 M3,19 H10 M15,17 L21,17 M18,14 V20 M20,5 V10",
        "M2,8 V2 H8 M16,2 H22 V8 M22,16 V22 H16 M8,22 H2 V16 M8,9 H9 M15,9 H16 M8,15 Q12,19 16,15",
        "M5,3 L20,12 L5,21 Z", "M4,7 H10 M4,2 V7 M4,7 A9,9 0 1 1 4,17 M10,8 L16,12 L10,16 Z",
        "M5,5 H19 V19 H5 Z", "M2,12 Q12,0 22,12 Q12,24 2,12 Z M15,12 A3,3 0 1 1 9,12 A3,3 0 1 1 15,12",
        "M4,6 H21 M4,12 H21 M4,18 H21 M8,3 V9 M16,9 V15 M11,15 V21"
    ];
}
