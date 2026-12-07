namespace BitSprint.Deployment;

internal sealed class ControlledDemo(IConfiguration configuration)
{
    private static readonly HashSet<string> UnavailableAccountRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        "/Account/Register",
        "/Account/RegisterConfirmation",
        "/Account/ConfirmEmail",
        "/Account/ConfirmEmailChange",
        "/Account/ResendEmailConfirmation",
        "/Account/ForgotPassword",
        "/Account/ForgotPasswordConfirmation",
        "/Account/ResetPassword",
        "/Account/ResetPasswordConfirmation",
        "/Account/InvalidPasswordReset",
        "/Account/Manage/Email",
        "/Account/ExternalLogin",
        "/Account/PerformExternalLogin",
        "/Account/Manage/ExternalLogins",
        "/Account/Manage/LinkExternalLogin",
    };

    public bool Enabled { get; } = configuration.GetValue<bool>("ControlledDemo:Enabled");

    public static void RestrictAccountRoutes(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (UnavailableAccountRoutes.Contains(context.Request.Path.Value?.TrimEnd('/') ?? ""))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context);
        });
    }
}
