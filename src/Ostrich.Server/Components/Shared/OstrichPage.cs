using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;
using Ostrich.Server.Data;

namespace Ostrich.Server.Components.Shared;

/// <summary>Base for interactive pages: current user, and running changes with a status message.</summary>
public abstract class OstrichPage : ComponentBase
{
    [CascadingParameter] private Task<AuthenticationState> AuthState { get; set; } = default!;

    [Inject] protected IJSRuntime JS { get; set; } = default!;

    protected ClaimsPrincipal User { get; private set; } = new();
    protected string Actor => User.Identity?.Name ?? "unknown";
    protected string? Error { get; set; }
    protected string? Message { get; set; }
    protected bool Busy { get; set; }

    protected override async Task OnInitializedAsync()
    {
        User = (await AuthState).User;
        await LoadAsync();
    }

    protected ValueTask<bool> ConfirmAsync(string question) => JS.InvokeAsync<bool>("confirm", question);

    protected virtual Task LoadAsync() => Task.CompletedTask;

    /// <summary>Runs a change, shows the outcome, and reloads the page data when it worked.</summary>
    protected async Task<bool> RunAsync(Func<Task> change, string? success = null)
    {
        Error = null;
        Message = null;
        Busy = true;
        try
        {
            await change();
            Message = success;
            await LoadAsync();
            return true;
        }
        catch (Exception ex)
        {
            Error = DbErrors.Describe(ex);
            return false;
        }
        finally
        {
            Busy = false;
        }
    }
}
