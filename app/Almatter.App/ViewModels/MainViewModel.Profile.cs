using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Almatter.App.Interop;
using Almatter.App.Localization;
using Almatter.App.Services;

namespace Almatter.App.ViewModels;

/// <summary>
/// The "My profile" settings page: the user's first name, last name and
/// nickname, which everyone else sees. They live on the server, so the page
/// reads them fresh each time it opens and writes only the fields that
/// changed. A field the user's organisation fills itself (a company
/// directory, a sign-in provider) is shown greyed: the server would refuse it.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Mattermost keeps at most this many characters in each name (the core checks it too).</summary>
    public const int ProfileNameMaxLength = 64;

    /// <summary>The names as the server last gave them, to tell which fields changed.</summary>
    private UserDto? _savedProfile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProfileShownName), nameof(CanSaveProfile))]
    private string _profileFirstName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProfileShownName), nameof(CanSaveProfile))]
    private string _profileLastName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProfileShownName), nameof(CanSaveProfile))]
    private string _profileNickname = "";

    [ObservableProperty]
    private bool _isProfileFirstNameEditable = true;

    [ObservableProperty]
    private bool _isProfileLastNameEditable = true;

    [ObservableProperty]
    private bool _isProfileNicknameEditable = true;

    [ObservableProperty]
    private bool _profileHasLockedField;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveProfile))]
    private bool _isProfileBusy;

    /// <summary>"Saved", or why it was not. Null for nothing to say.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProfileStatus))]
    private string? _profileStatusText;

    [ObservableProperty]
    private bool _isProfileStatusError;

    public bool HasProfileStatus => !string.IsNullOrEmpty(ProfileStatusText);

    public string ProfileUsername => "@" + _session.User.Username;

    /// <summary>The name the others see, worked out from the fields as typed — the same order Mattermost uses.</summary>
    public string ProfileShownName => new UserDto
    {
        Username = _session.User.Username,
        FirstName = ProfileFirstName.Trim(),
        LastName = ProfileLastName.Trim(),
        Nickname = ProfileNickname.Trim(),
    }.DisplayName;

    public bool CanSaveProfile => !IsProfileBusy && _savedProfile is not null && ChangedProfileFields() is not (null, null, null);

    /// <summary>Each name that differs from the saved one, trimmed; null for one left as it is or that the server manages.</summary>
    private (string? FirstName, string? LastName, string? Nickname) ChangedProfileFields()
    {
        if (_savedProfile is not { } saved)
        {
            return (null, null, null);
        }
        string? Changed(string typed, string current, bool editable) =>
            editable && typed.Trim() != current ? typed.Trim() : null;
        return (
            Changed(ProfileFirstName, saved.FirstName, IsProfileFirstNameEditable),
            Changed(ProfileLastName, saved.LastName, IsProfileLastNameEditable),
            Changed(ProfileNickname, saved.Nickname, IsProfileNicknameEditable));
    }

    /// <summary>
    /// Fills the page from the server. Called each time the page is shown:
    /// the names may have changed elsewhere (the web client, an administrator)
    /// since the last time. Until the answer comes, the session's copy shows.
    /// </summary>
    public async Task LoadProfileAsync()
    {
        if (IsProfileBusy)
        {
            return;
        }
        ProfileStatusText = null;
        if (_savedProfile is null)
        {
            FillProfileFields(_session.User);
        }
        IsProfileBusy = true;
        try
        {
            var profile = await _service.GetMyProfileAsync(_session.BaseUrl, _session.Token);
            IsProfileFirstNameEditable = !profile.FirstNameLocked;
            IsProfileLastNameEditable = !profile.LastNameLocked;
            IsProfileNicknameEditable = !profile.NicknameLocked;
            ProfileHasLockedField = profile.FirstNameLocked || profile.LastNameLocked || profile.NicknameLocked;
            _savedProfile = profile.User;
            FillProfileFields(profile.User);
            AdoptOwnNames(profile.User);
        }
        catch (MattermostServiceException ex)
        {
            // Offline, most likely: the fields keep the session's copy, but
            // nothing can be saved until the server has answered once.
            ShowProfileStatus(Loc.S.ProfileLoadFailed(ex.Message), isError: true);
        }
        finally
        {
            IsProfileBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveProfileAsync()
    {
        if (!CanSaveProfile)
        {
            return;
        }
        var (firstName, lastName, nickname) = ChangedProfileFields();
        if (new[] { firstName, lastName, nickname }.Any(n => n is not null && !IsAcceptableName(n)))
        {
            ShowProfileStatus(Loc.S.ProfileNameInvalid(ProfileNameMaxLength), isError: true);
            return;
        }

        IsProfileBusy = true;
        ProfileStatusText = null;
        try
        {
            var user = await _service.UpdateMyProfileAsync(_session.BaseUrl, _session.Token, _session.User.Id, firstName, lastName, nickname);
            _savedProfile = user;
            FillProfileFields(user);
            AdoptOwnNames(user);
            ShowProfileStatus(Loc.S.ProfileSaved, isError: false);
        }
        catch (MattermostServiceException ex)
        {
            ShowProfileStatus(Loc.S.ProfileSaveFailed(ex.Message), isError: true);
        }
        finally
        {
            IsProfileBusy = false;
        }
    }

    /// <summary>Puts the typed names back to the saved ones.</summary>
    [RelayCommand]
    private void ResetProfile()
    {
        if (_savedProfile is { } saved)
        {
            FillProfileFields(saved);
        }
        ProfileStatusText = null;
    }

    private void FillProfileFields(UserDto user)
    {
        ProfileFirstName = user.FirstName;
        ProfileLastName = user.LastName;
        ProfileNickname = user.Nickname;
        OnPropertyChanged(nameof(CanSaveProfile));
    }

    /// <summary>
    /// The session's copy of the user takes the server's names, and is
    /// remembered with them: the account line, the avatar's initials and
    /// one's own messages being sent all read from it.
    /// </summary>
    private void AdoptOwnNames(UserDto user)
    {
        var me = _session.User;
        if (me.FirstName == user.FirstName && me.LastName == user.LastName && me.Nickname == user.Nickname)
        {
            return;
        }
        me.FirstName = user.FirstName;
        me.LastName = user.LastName;
        me.Nickname = user.Nickname;
        SessionStore.Save(_session, makeActive: false);
        OnPropertyChanged(nameof(CurrentUserDisplayName));
        OnPropertyChanged(nameof(CurrentUserInitials));
    }

    private void ShowProfileStatus(string text, bool isError)
    {
        IsProfileStatusError = isError;
        ProfileStatusText = text;
    }

    /// <summary>
    /// The core refuses the same names: here it is only to say so in the
    /// interface's language before asking. Too long, or holding a control
    /// character or an invisible mark that reorders or hides text.
    /// </summary>
    internal static bool IsAcceptableName(string name)
    {
        if (name.EnumerateRunes().Count() > ProfileNameMaxLength)
        {
            return false;
        }
        foreach (var c in name)
        {
            if (char.IsControl(c)
                || c is >= (char)0x200B and <= (char)0x200F
                || c is >= (char)0x202A and <= (char)0x202E
                || c is >= (char)0x2060 and <= (char)0x2069
                || c == (char)0xFEFF)
            {
                return false;
            }
        }
        return true;
    }
}
