using Almatter.App.ViewModels;

namespace Almatter.App.Tests;

/// <summary>
/// The "My profile" page checks a name before sending it, to say what is
/// wrong in the interface's language. The core checks the same rule again
/// (checked_profile_name in client.rs); these keep the app's side honest.
/// </summary>
public class ProfileNameTests
{
    [Theory]
    [InlineData("")]
    [InlineData("Vincent")]
    [InlineData("Élodie-Anaïs d'Orléans")]
    [InlineData("李小龍")]
    public void Ordinary_names_pass(string name) => Assert.True(MainViewModel.IsAcceptableName(name));

    [Fact]
    public void The_length_limit_counts_characters_not_bytes()
    {
        Assert.True(MainViewModel.IsAcceptableName(new string('é', MainViewModel.ProfileNameMaxLength)));
        Assert.False(MainViewModel.IsAcceptableName(new string('é', MainViewModel.ProfileNameMaxLength + 1)));
    }

    [Theory]
    [InlineData(0x202E)] // right-to-left override
    [InlineData(0x2066)] // left-to-right isolate
    [InlineData(0x200B)] // zero-width space
    [InlineData(0xFEFF)] // zero-width no-break space
    [InlineData(0x0007)] // bell
    [InlineData(0x000A)] // line feed
    public void Hidden_and_control_characters_are_refused(int code)
    {
        var name = "ab" + (char)code + "cd";
        Assert.False(MainViewModel.IsAcceptableName(name));
    }
}
