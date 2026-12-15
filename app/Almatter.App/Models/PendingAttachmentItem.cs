using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Almatter.App.Models;

/// <summary>
/// A file waiting to go out with the next message sent from this composer:
/// already uploaded (<see cref="FileId"/> set), being uploaded, or only noted
/// (dropped on the window — <see cref="LocalPath"/> set, uploaded when the
/// message is sent). A drop can land anywhere, by mistake too, so nothing of
/// it leaves the machine before the user presses Send.
///
/// A picked or pasted file shows as soon as it is chosen, while it uploads,
/// with a bar that fills as it goes: a large image can take several seconds,
/// and with nothing on screen until the end the paste looked like it had
/// failed.
/// </summary>
public sealed partial class PendingAttachmentItem : ObservableObject
{
    /// <summary>The server's id once uploaded; null until then.</summary>
    public string? FileId { get; set; }

    /// <summary>The file on disk, for one that isn't uploaded yet.</summary>
    public string? LocalPath { get; init; }

    public required string FileName { get; init; }

    /// <summary>
    /// The upload in flight, if one is: whoever needs the file id (the paste
    /// that started it, or Send pressed meanwhile) awaits this same task, so
    /// a file is never uploaded twice. Set back to null when it fails, so a
    /// retry starts a new one. Read and written on the UI thread only.
    /// </summary>
    public Task<bool>? Upload { get; set; }

    /// <summary>True from the start of the upload to its end; the bar and the percentage show meanwhile.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText))]
    public partial bool IsUploading { get; set; }

    /// <summary>
    /// Every byte handed to the network, the server not done yet: it stores
    /// the file and, for an image, draws its thumbnail and preview, which
    /// took 4 s for a 3.8 MB screenshot on the user's server (2026-12-15)
    /// while the bytes themselves left in 0.1 s. The chip says so instead
    /// of sitting still at the end of its bar.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText))]
    public partial bool IsFinishing { get; set; }

    /// <summary>The bar sweeps back and forth while finishing, unless performance mode is on: then it just stays full.</summary>
    [ObservableProperty]
    public partial bool IsBarAnimated { get; set; }

    /// <summary>From 0 to 1: the share of the file sent.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText))]
    public partial double Progress { get; set; }

    /// <summary>"42 %" while uploading (French puts a narrow no-break space before the sign, English none), "Finalisation…" once every byte is sent, empty otherwise.</summary>
    public string ProgressText => !IsUploading ? "" : IsFinishing ? Localization.Loc.S.UploadFinishing : Percent((int)(Progress * 100));

    private static readonly string NarrowNoBreakSpace = ((char)0x202F).ToString();

    private static string Percent(int value) =>
        Localization.Loc.Instance.Language == Localization.AppLanguage.French ? value + NarrowNoBreakSpace + "%" : value + "%";
}
