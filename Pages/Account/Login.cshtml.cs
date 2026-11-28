using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Roma.Models;
using System.Security.Claims;

namespace Roma.Pages.Account
{
    public class LoginModel : PageModel
    {
        private const int MinSubmitSeconds = 2;
        private const int MaxLoginRequestsPerMinute = 10;
        private static readonly TimeSpan LoginRateWindow = TimeSpan.FromMinutes(1);

        private readonly UserManager<User> _userManager;
        private readonly SignInManager<User> _signInManager;
        private readonly IMemoryCache _cache;
        private readonly IConfiguration _configuration;
        private readonly ILogger<LoginModel> _logger;
        private readonly bool _requireConfirmedAccount;

        public LoginModel(
            UserManager<User> userManager,
            SignInManager<User> signInManager,
            IMemoryCache cache,
            IConfiguration configuration,
            IOptions<IdentityOptions> identityOptions,
            ILogger<LoginModel> logger)
        {
            _userManager = userManager;
            _signInManager = signInManager;
            _cache = cache;
            _configuration = configuration;
            _logger = logger;
            _requireConfirmedAccount = identityOptions.Value.SignIn.RequireConfirmedAccount;
        }

        [BindProperty]
        public InputModel Input { get; set; } = new InputModel();

        [BindProperty(SupportsGet = true)]
        public string? ReturnUrl { get; set; }

        public string? ErrorMessage { get; set; }
        public bool HasGoogleLogin { get; set; }

        [BindProperty]
        public string? Website { get; set; }

        [BindProperty]
        public long FormStartedAtUnix { get; set; }

        public class InputModel
        {
            public string Email { get; set; } = null!;
            public string Password { get; set; } = null!;
            public bool RememberMe { get; set; }
        }

        public async Task OnGetAsync(string? returnUrl = null)
        {
            ReturnUrl = returnUrl;
            FormStartedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            HasGoogleLogin = await HasGoogleLoginAsync();

            if (!HasGoogleLogin)
            {
                var googleClientId = Environment.GetEnvironmentVariable("Authentication__Google__ClientId")
                    ?? _configuration["Authentication:Google:ClientId"];
                var hasGoogleConfig = !string.IsNullOrWhiteSpace(googleClientId);

                if (hasGoogleConfig)
                {
                    _logger.LogInformation("Google login provider listesinde bulunamadı. GoogleConfigVar={HasGoogleConfig}", hasGoogleConfig);
                }
            }
        }

        public async Task<IActionResult> OnPostAsync(string? returnUrl = null)
        {
            var safeReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : Url.Content("~/");
            var loginIdentifier = (Input.Email ?? string.Empty).Trim();

            if (!IsHumanLikeSubmission())
            {
                ErrorMessage = "İstek doğrulanamadı.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            if (!TryConsumeRateLimit(loginIdentifier))
            {
                ErrorMessage = "Çok sık deneme yaptınız. Lütfen 1 dakika sonra tekrar deneyin.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            if (string.IsNullOrWhiteSpace(loginIdentifier) || string.IsNullOrWhiteSpace(Input.Password))
            {
                ErrorMessage = "E-posta ve şifre gereklidir.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            var user = await _userManager.FindByEmailAsync(loginIdentifier)
                       ?? await _userManager.FindByNameAsync(loginIdentifier);

            if (user == null)
            {
                _logger.LogWarning("Login failed: user not found for '{LoginIdentifier}'.", loginIdentifier);
                ErrorMessage = "Geçersiz giriş.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            if (_requireConfirmedAccount && !await _userManager.IsEmailConfirmedAsync(user))
            {
                _logger.LogInformation("Login blocked: unconfirmed account for user '{UserId}'.", user.Id);
                ErrorMessage = "Hesabınız henüz onaylanmamış. Lütfen e-posta onayını tamamlayın.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            if (!await _userManager.HasPasswordAsync(user))
            {
                _logger.LogInformation("Login blocked: user '{UserId}' has no local password.", user.Id);
                ErrorMessage = "Bu hesap Google ile oluşturulmuş görünüyor. Google ile giriş yapın veya Şifremi Unuttum ile şifre oluşturun.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            var signInResult = await _signInManager.PasswordSignInAsync(user, Input.Password, Input.RememberMe, lockoutOnFailure: true);
            if (signInResult.IsLockedOut)
            {
                _logger.LogWarning("Login blocked: user '{UserId}' is locked out.", user.Id);
                ErrorMessage = "Hesabınız geçici olarak kilitlendi. Lütfen daha sonra tekrar deneyin.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            if (signInResult.IsNotAllowed)
            {
                _logger.LogInformation("Login blocked: user '{UserId}' is not allowed to sign in.", user.Id);
                ErrorMessage = "Hesabınız şu an girişe uygun değil.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            if (signInResult.RequiresTwoFactor)
            {
                _logger.LogInformation("Two-factor is disabled by policy. Signing in user '{UserId}' without authenticator step.", user.Id);
                var disable2FaResult = await _userManager.SetTwoFactorEnabledAsync(user, false);
                if (!disable2FaResult.Succeeded)
                {
                    _logger.LogWarning("Could not disable TwoFactorEnabled for user '{UserId}'. Proceeding with password-only sign-in.", user.Id);
                }

                await _signInManager.SignInAsync(user, Input.RememberMe);
                return LocalRedirect(safeReturnUrl!);
            }

            if (signInResult.Succeeded)
            {
                if (await _userManager.IsInRoleAsync(user, "Admin"))
                {
                    TempData["ShowPendingReviewsPopup"] = "1";
                }
                return LocalRedirect(safeReturnUrl!);
            }

            _logger.LogWarning("Login failed: invalid password for user '{UserId}'.", user.Id);
            ErrorMessage = "Geçersiz giriş.";
            HasGoogleLogin = await HasGoogleLoginAsync();
            return Page();
        }

        public IActionResult OnPostGoogle(string? returnUrl = null)
        {
            var callbackUrl = Url.Page(
                "/Account/Login",
                pageHandler: "ExternalLoginCallback",
                values: new { returnUrl },
                protocol: Request.Scheme);

            var properties = _signInManager.ConfigureExternalAuthenticationProperties("Google", callbackUrl);
            return Challenge(properties, "Google");
        }

        public async Task<IActionResult> OnGetExternalLoginCallbackAsync(string? returnUrl = null, string? remoteError = null)
        {
            var safeReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : Url.Content("~/");

            if (!string.IsNullOrWhiteSpace(remoteError))
            {
                ErrorMessage = $"Google ile giriş hatası: {remoteError}";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            var info = await _signInManager.GetExternalLoginInfoAsync();
            if (info == null)
            {
                ErrorMessage = "Google giriş bilgisi alınamadı. Lütfen tekrar deneyin.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            var signInResult = await _signInManager.ExternalLoginSignInAsync(
                info.LoginProvider,
                info.ProviderKey,
                isPersistent: false,
                bypassTwoFactor: true);

            if (signInResult.Succeeded)
            {
                return LocalRedirect(safeReturnUrl!);
            }

            if (signInResult.IsLockedOut)
            {
                ErrorMessage = "Hesabınız geçici olarak kilitlendi. Lütfen daha sonra tekrar deneyin.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            var email = info.Principal.FindFirstValue(ClaimTypes.Email);
            if (string.IsNullOrWhiteSpace(email))
            {
                ErrorMessage = "Google hesabından e-posta bilgisi alınamadı.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            var user = await _userManager.FindByEmailAsync(email);
            if (user == null)
            {
                user = new User
                {
                    UserName = email,
                    Email = email,
                    EmailConfirmed = true
                };

                var createResult = await _userManager.CreateAsync(user);
                if (!createResult.Succeeded)
                {
                    ErrorMessage = "Google hesabı ile giriş için kullanıcı oluşturulamadı.";
                    HasGoogleLogin = await HasGoogleLoginAsync();
                    return Page();
                }
            }

            var addLoginResult = await _userManager.AddLoginAsync(user, info);
            if (!addLoginResult.Succeeded)
            {
                ErrorMessage = "Google hesabı ilişkilendirilemedi. Lütfen tekrar deneyin.";
                HasGoogleLogin = await HasGoogleLoginAsync();
                return Page();
            }

            await _signInManager.SignInAsync(user, isPersistent: false);
            return LocalRedirect(safeReturnUrl!);
        }

        private async Task<bool> HasGoogleLoginAsync()
        {
            var schemes = await _signInManager.GetExternalAuthenticationSchemesAsync();
            return schemes.Any(s => string.Equals(s.Name, "Google", StringComparison.OrdinalIgnoreCase));
        }

        private bool IsHumanLikeSubmission()
        {
            if (!string.IsNullOrWhiteSpace(Website))
            {
                return false;
            }

            if (FormStartedAtUnix <= 0)
            {
                return false;
            }

            var elapsed = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - FormStartedAtUnix;
            return elapsed >= MinSubmitSeconds;
        }

        private bool TryConsumeRateLimit(string loginIdentifier)
        {
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var identityPart = string.IsNullOrWhiteSpace(loginIdentifier) ? "empty" : loginIdentifier.ToLowerInvariant();
            var key = $"login-rate:{ip}:{identityPart}";
            var current = _cache.Get<int?>(key) ?? 0;

            if (current >= MaxLoginRequestsPerMinute)
            {
                return false;
            }

            _cache.Set(key, current + 1, LoginRateWindow);
            return true;
        }
    }
}
