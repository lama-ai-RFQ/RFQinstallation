using RfqInstaller.Core.Security;
using Xunit;

namespace RfqInstaller.Core.Tests;

public class WindowsLogonCheckTests
{
    private static readonly int[] LogonTypes = [2, 5, 8, 4, 3];
    private readonly List<(string? Domain, string User, int LogonType)> _attempts = [];

    [Fact]
    public void AWrongPasswordIsTriedOnceOnALocalAccount()
    {
        var error = Check([], (_, _, _) => WindowsLogonCheck.LogonFailure);

        Assert.Equal(WindowsLogonCheck.LogonFailure, error);
        Assert.Equal([("PC", "anna", 2)], _attempts);
    }

    [Fact]
    public void ALinkedMicrosoftAccountIsTriedOnceUnderEachOfItsTwoNames()
    {
        // The same address in another case is the same account.
        var error = Check(["anna@example.com", "Anna@Example.com"], (_, _, _) => WindowsLogonCheck.LogonFailure);

        Assert.Equal(WindowsLogonCheck.LogonFailure, error);
        Assert.Equal([("PC", "anna", 2), ("MicrosoftAccount", "anna@example.com", 2)], _attempts);
    }

    [Fact]
    public void TheMicrosoftPasswordIsAcceptedWhenTheLocalNameRefusesIt()
    {
        var error = Check(["anna@example.com"], (domain, _, _) =>
            domain == "MicrosoftAccount" ? WindowsLogonCheck.Accepted : WindowsLogonCheck.LogonFailure);

        Assert.Equal(WindowsLogonCheck.Accepted, error);
    }

    [Fact]
    public void AnotherWayOfSigningInIsTriedOnlyWhereWindowsDoesNotAllowThisOne()
    {
        var error = Check([], (_, _, logonType) =>
            logonType == 8 ? WindowsLogonCheck.Accepted : WindowsLogonCheck.LogonTypeNotGranted);

        Assert.Equal(WindowsLogonCheck.Accepted, error);
        Assert.Equal([2, 5, 8], _attempts.Select(attempt => attempt.LogonType));
    }

    [Theory]
    [InlineData(WindowsLogonCheck.AccountLockedOut)]
    [InlineData(WindowsLogonCheck.PasswordExpired)]
    [InlineData(WindowsLogonCheck.PasswordMustChange)]
    [InlineData(WindowsLogonCheck.AccountDisabled)]
    [InlineData(WindowsLogonCheck.AccountRestriction)]
    public void AnAccountThatCannotSignInIsNotTriedAgain(int problem)
    {
        Assert.Equal(problem, Check(["anna@example.com"], (_, _, _) => problem));
        Assert.Single(_attempts);
    }

    [Fact]
    public void EachRefusalSaysWhatToDo()
    {
        string Message(int error) => WindowsLogonCheck.PromptMessage(@"PC\anna", error);

        Assert.StartsWith("Enter the Windows password", Message(WindowsLogonCheck.Accepted));
        Assert.Contains("not accepted", Message(WindowsLogonCheck.LogonFailure));
        Assert.Contains("locked", Message(WindowsLogonCheck.AccountLockedOut));
        Assert.Contains("10 minutes", Message(WindowsLogonCheck.AccountLockedOut));
        Assert.DoesNotContain("not accepted", Message(WindowsLogonCheck.AccountLockedOut));
        Assert.Contains("expired", Message(WindowsLogonCheck.PasswordExpired));
        Assert.Contains("expired", Message(WindowsLogonCheck.PasswordMustChange));
        Assert.Contains("turned off", Message(WindowsLogonCheck.AccountDisabled));
        Assert.Contains("does not know", Message(WindowsLogonCheck.NoSuchAccount));
    }

    private int Check(string[] emails, Func<string?, string, int, int> answer) =>
        WindowsLogonCheck.Run(WindowsLogonCheck.Identities("PC", "anna", emails), LogonTypes, (domain, user, logonType) =>
        {
            _attempts.Add((domain, user, logonType));
            return answer(domain, user, logonType);
        });
}
