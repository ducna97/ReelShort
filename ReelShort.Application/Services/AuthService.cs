using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using ReelShort.Application.Common.Exceptions;
using ReelShort.Application.DTOs.Auth;
using ReelShort.Application.Interfaces;
using ReelShort.Domain.Entities;

namespace ReelShort.Application.Services;

public class AuthService : IAuthService
{
    private const string DuplicateEmailMessage = "Email này đã được đăng ký. Vui lòng sử dụng email khác hoặc đăng nhập.";
    private const string DuplicateUsernameMessage = "Tên người dùng này đã tồn tại. Vui lòng chọn tên khác.";
    private const string GenericConflictMessage = "Email hoặc tên người dùng đã tồn tại. Vui lòng kiểm tra lại.";

    private readonly ILogger<AuthService> _logger;
    private readonly IRepository<User> _userRepository;
    private readonly IRepository<RefreshToken> _refreshTokenRepository;
    private readonly IJwtService _jwtService;
    private readonly ITokenBlacklistService _tokenBlacklistService;
    
    public AuthService(ILogger<AuthService> logger,
        IRepository<User> userRepository,
        IRepository<RefreshToken> refreshTokenRepository,
        IJwtService jwtService,
        ITokenBlacklistService tokenBlacklistService)
    {
        _logger = logger;
        _userRepository = userRepository;
        _refreshTokenRepository = refreshTokenRepository;
        _jwtService = jwtService;
        _tokenBlacklistService = tokenBlacklistService;
    }
    
    #region Main methods
    public async Task<AuthResponse> RegisterAsync(RegisterRequest request)
    {
        var email = request.Email?.Trim() ?? string.Empty;
        var username = request.Username?.Trim() ?? string.Empty;

        try
        {
            if (string.IsNullOrWhiteSpace(username))
            {
                throw new AuthRegistrationException("Vui lòng nhập tên người dùng.", 400);
            }

            if (string.IsNullOrWhiteSpace(email))
            {
                throw new AuthRegistrationException("Vui lòng nhập email.", 400);
            }

            _logger.LogInformation("[RegisterAsync] Start to register user with email: {Email}", email);

            var normalizedEmail = email.ToUpperInvariant();
            var normalizedUsername = username.ToUpperInvariant();

            // Check if email already exists
            var emailExists = await _userRepository.AnyAsync(u => u.Email.ToUpper() == normalizedEmail);
            if (emailExists)
            {
                _logger.LogWarning("[RegisterAsync] Email already exists: {Email}.", email);
                throw new AuthRegistrationException(DuplicateEmailMessage, 409);
            }

            // Check if username already exists
            var usernameExists = await _userRepository.AnyAsync(u => u.Username.ToUpper() == normalizedUsername);
            if (usernameExists)
            {
                _logger.LogWarning("[RegisterAsync] Username already exists: {Username}.", username);
                throw new AuthRegistrationException(DuplicateUsernameMessage, 409);
            }

            // Create new user
            var user = new User
            {
                Id = Guid.NewGuid(),
                Username = username,
                Email = email,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password),
                DisplayName = username,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CreatedBy = username,
                UpdatedBy = username,
            };

            await _userRepository.AddAsync(user);
            await _userRepository.SaveChangesAsync();

            // Generate JWT token
            var token = _jwtService.GenerateToken(user.Id, user.Email, user.Username);

            _logger.LogInformation("[RegisterAsync] End to register user with email: {Email}.", email);

            return new AuthResponse
            {
                Id = user.Id,
                Username = user.Username,
                Email = user.Email,
                AvatarUrl = user.AvatarUrl ?? string.Empty,
                Token = token,
            };
        }
        catch (UniqueConstraintException ex)
        {
            _logger.LogWarning(ex, "[RegisterAsync] Unique constraint violation ({ConstraintName}) for email: {Email}.", ex.ConstraintName, email);

            var conflictMessage = string.Equals(ex.ConstraintName, "IX_Users_Email", StringComparison.OrdinalIgnoreCase)
                ? DuplicateEmailMessage
                : string.Equals(ex.ConstraintName, "IX_Users_Username", StringComparison.OrdinalIgnoreCase)
                    ? DuplicateUsernameMessage
                    : GenericConflictMessage;

            throw new AuthRegistrationException(conflictMessage, 409);
        }
        catch (AuthRegistrationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[RegisterAsync] Registration failed for email: {Email}.", email);
            throw;
        }
    }

    public async Task<AuthResponse> LoginAsync(LoginRequest request)
    {
        try
        {
            _logger.LogInformation("[LoginAsync] Start to login with email: {Email}.", request.Email);
            
            // Find user by email
            var user = await _userRepository.FirstOrDefaultAsync(u => u.Email == request.Email);
            if (user == null)
            {
                _logger.LogError($"[LoginAsync] Email {request.Email} not found.");
                throw new Exception("[LoginAsync] Invalid email or password.");
            }

            if (string.IsNullOrWhiteSpace(user.PasswordHash))
            {
                _logger.LogWarning("[LoginAsync] User {Email} does not have a local password hash.", request.Email);
                throw new InvalidOperationException("[LoginAsync] This account does not support password login.");
            }

            // Verify password
            if (!BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash))
            {
                _logger.LogWarning("[LoginAsync] Invalid credentials for email: {Email}.", request.Email);
                throw new Exception("[LoginAsync] Invalid credentials for email.");
            }

            _logger.LogInformation("[LoginAsync] End to login with email: {Email}.", request.Email);
            
            return await BuildAuthResponseAsync(user);
        }
        catch (Exception ex)
        {
            _logger.LogError($"[LoginAsync] Error: {ex.Message}", ex);
            throw new Exception($"[LoginAsync] An error occurred during login: {ex.Message}");
        }
    }
    
    public async Task LogoutAsync(string accessToken, Guid currentUserId, string? refreshToken = null)
    {
        try
        {
            _logger.LogInformation("[LogoutAsync] Start logout.");

            var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
            var jwtToken = handler.ReadJwtToken(accessToken);
            var expiry = jwtToken.ValidTo - DateTime.UtcNow;

            if (expiry > TimeSpan.Zero)
            {
                await _tokenBlacklistService.BlacklistTokenAsync(accessToken, expiry);
            }

            if (!string.IsNullOrEmpty(refreshToken))
            {
                var refreshTokenHash = HashRefreshToken(refreshToken);
                var existingRefreshToken = await _refreshTokenRepository.FirstOrDefaultAsync(x => x.TokenHash == refreshTokenHash
                    && x.UserId == currentUserId, true);

                if (existingRefreshToken != null && !existingRefreshToken.IsRevoked)
                {
                    existingRefreshToken.IsRevoked = true;
                    existingRefreshToken.RevokedAt = DateTime.UtcNow;
                    existingRefreshToken.UpdatedAt = DateTime.UtcNow;
                    await _refreshTokenRepository.UpdateAsync(existingRefreshToken);
                    await _refreshTokenRepository.SaveChangesAsync();
                }
            }

            _logger.LogInformation("[LogoutAsync] Logout successful.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[LogoutAsync] Error: {Message}", ex.Message);
            throw new Exception($"[LogoutAsync] {ex.Message}");
        }
    }

    public async Task<AuthResponse> ExternalLoginAsync(ValidatedExternalIdentity identity)
    {
        try
        {
            _logger.LogInformation("[ExternalLoginAsync] Start external login for provider {Provider}.", identity.Provider);

            var incomingAvatarUrl = NormalizeExternalAvatarUrl(identity.AvatarUrl);

            var user = await _userRepository.FirstOrDefaultAsync(
                u => u.ExternalProvider == identity.Provider && u.ExternalSubject == identity.Subject,
                isTracking: true);
            if (user == null)
            {
                var normalizedEmail = identity.Email.ToUpperInvariant();
                var emailOwner = await _userRepository.FirstOrDefaultAsync(u => u.Email.ToUpper() == normalizedEmail);
                if (emailOwner != null)
                {
                    throw new ExternalAuthException("Email này đã thuộc về một tài khoản. Hãy đăng nhập bằng phương thức đã sử dụng trước đó.", 409);
                }

                user = new User
                {
                    Id = Guid.NewGuid(),
                    Username = BuildExternalUsername(identity.Email),
                    Email = identity.Email,
                    DisplayName = identity.Name,
                    AvatarUrl = incomingAvatarUrl,
                    ExternalProvider = identity.Provider,
                    ExternalSubject = identity.Subject,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    CreatedBy = identity.Provider,
                    UpdatedBy = identity.Provider,
                };
                
                await _userRepository.AddAsync(user);
                await _userRepository.SaveChangesAsync();
                
                _logger.LogInformation("[ExternalLoginAsync] Created new user from {Provider}: {UserId}", identity.Provider, user.Id);
            }
            else if (!string.IsNullOrEmpty(incomingAvatarUrl)
                && !string.Equals(user.AvatarUrl, incomingAvatarUrl, StringComparison.Ordinal))
            {
                user.AvatarUrl = incomingAvatarUrl;
                user.UpdatedAt = DateTime.UtcNow;
                user.UpdatedBy = identity.Provider;

                await _userRepository.UpdateAsync(user);
                await _userRepository.SaveChangesAsync();

                _logger.LogInformation(
                    "[ExternalLoginAsync] Updated avatar URL for {Provider} user {UserId}.",
                    identity.Provider,
                    user.Id);
            }

            _logger.LogInformation("[ExternalLoginAsync] External login completed for {Provider}, user {UserId}.", identity.Provider, user.Id);
            
            return await BuildAuthResponseAsync(user);
        }
        catch (ExternalAuthException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ExternalLoginAsync] External login failed for {Provider}.", identity.Provider);
            throw;
        }
    }
    
    public async Task<AuthResponse> RefreshTokenAsync(string refreshToken)
    {
        try
        {
            _logger.LogInformation("[RefreshTokenAsync] Start refreshing token.");

            var incomingTokenHash = HashRefreshToken(refreshToken);
            var existingRefreshToken = await _refreshTokenRepository.FirstOrDefaultAsync(x => x.TokenHash == incomingTokenHash, true);

            if (existingRefreshToken == null)
            {
                _logger.LogWarning("[RefreshTokenAsync] Refresh token not found.");
                throw new AuthSessionException("Refresh token not found.");
            }

            if (!existingRefreshToken.IsActive)
            {
                _logger.LogWarning("[RefreshTokenAsync] Refresh token is expired or revoked.");
                throw new AuthSessionException("Refresh token is expired or revoked.");
            }

            var user = await _userRepository.GetByIdAsync(existingRefreshToken.UserId);
            if (user == null)
            {
                _logger.LogWarning("[RefreshTokenAsync] User not found.");
                throw new AuthSessionException("User not found.");
            }

            var newRawRefreshToken = GenerateRefreshToken();
            var newRefreshTokenHash = HashRefreshToken(newRawRefreshToken);

            // Revoke token cũ
            existingRefreshToken.IsRevoked = true;
            existingRefreshToken.RevokedAt = DateTime.UtcNow;
            existingRefreshToken.ReplacedByTokenHash = newRefreshTokenHash;
            existingRefreshToken.UpdatedAt = DateTime.UtcNow;
            existingRefreshToken.UpdatedBy = user.Username;

            await _refreshTokenRepository.UpdateAsync(existingRefreshToken);

            // Lưu hash của token mới
            var newRefreshToken = new RefreshToken
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                TokenHash = newRefreshTokenHash,
                ExpiresAt = DateTime.UtcNow.AddDays(7),
                IsRevoked = false,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CreatedBy = user.Username,
                UpdatedBy = user.Username
            };

            await _refreshTokenRepository.AddAsync(newRefreshToken);
            await _refreshTokenRepository.SaveChangesAsync();

            var accessToken = _jwtService.GenerateToken(user.Id, user.Email, user.Username);

            _logger.LogInformation("[RefreshTokenAsync] Token refreshed successfully for user: {UserId}", user.Id);

            return new AuthResponse
            {
                Id = user.Id,
                Username = user.Username,
                Email = user.Email,
                AvatarUrl = user.AvatarUrl ?? string.Empty,
                AccessToken = accessToken,
                RefreshToken = newRawRefreshToken,
                RefreshTokenExpiryTime = newRefreshToken.ExpiresAt
            };
        }
        catch (AuthSessionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[RefreshTokenAsync] Error: {Message}", ex.Message);
            throw new Exception($"[RefreshTokenAsync] {ex.Message}");
        }
    }

    public async Task<CurrentUserResponse?> GetCurrentUserAsync(Guid userId)
    {
        var user = await _userRepository.GetByIdAsync(userId);
        if (user == null)
        {
            return null;
        }

        return new CurrentUserResponse
        {
            Id = user.Id,
            Username = user.Username,
            Email = user.Email,
            DisplayName = user.DisplayName,
            AvatarUrl = user.AvatarUrl ?? string.Empty
        };
    }
    #endregion Main methods

    #region Private methods
    private static string? NormalizeExternalAvatarUrl(string? avatarUrl)
    {
        if (string.IsNullOrWhiteSpace(avatarUrl))
        {
            return null;
        }

        var trimmed = avatarUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        return trimmed;
    }

    private static string GenerateRefreshToken()
    {
        var randomBytes = RandomNumberGenerator.GetBytes(64);
        return Convert.ToBase64String(randomBytes);
    }
    
    private static string HashRefreshToken(string refreshToken)
    {
        var tokenBytes = Encoding.UTF8.GetBytes(refreshToken);
        var hashBytes = SHA256.HashData(tokenBytes);

        return Convert.ToHexString(hashBytes);
    }

    private static string BuildExternalUsername(string email)
    {
        const int maxUsernameLength = 100;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var localPart = email.Split('@', 2)[0];
        var maxLocalLength = maxUsernameLength - suffix.Length - 1;
        var safeLocalPart = localPart.Length > maxLocalLength
            ? localPart[..maxLocalLength]
            : localPart;
        return $"{safeLocalPart}_{suffix}";
    }
    
    private async Task<AuthResponse> BuildAuthResponseAsync(User user)
    {
        var accessToken = _jwtService.GenerateToken(user.Id, user.Email, user.Username);

        // Token gốc chỉ trả về client
        var rawRefreshToken = GenerateRefreshToken();
        
        // Hash mới được lưu DB
        var refreshTokenHash = HashRefreshToken(rawRefreshToken);
        var refreshTokenExpiry = DateTime.UtcNow.AddDays(7);

        var refreshToken = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = refreshTokenHash,
            ExpiresAt = refreshTokenExpiry,
            IsRevoked = false,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            CreatedBy = user.Username,
            UpdatedBy = user.Username
        };

        await _refreshTokenRepository.AddAsync(refreshToken);
        await _refreshTokenRepository.SaveChangesAsync();

        return new AuthResponse
        {
            Id = user.Id,
            Username = user.Username,
            Email = user.Email,
            AvatarUrl = user.AvatarUrl ?? string.Empty,
            AccessToken = accessToken,
            RefreshToken = rawRefreshToken,
            RefreshTokenExpiryTime = refreshTokenExpiry
        };
    }
    #endregion Private methods
}
