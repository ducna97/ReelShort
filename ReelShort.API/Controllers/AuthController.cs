using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using ReelShort.Application.Common.Exceptions;
using ReelShort.Application.DTOs.Auth;
using ReelShort.Application.Interfaces;
using ReelShort.Domain.Enums;

namespace ReelShort.API.Controllers;

[Route("api/auth")]
public class AuthController : BaseControllerAPI
{
    private readonly IAuthService _authService;
    
    public AuthController(IAuthService authService)
    {
        _authService = authService;
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> Me()
    {
        if (CurrentUserId == Guid.Empty)
        {
            return ErrorResponse(401, "Phiên đăng nhập không hợp lệ.");
        }

        var result = await _authService.GetCurrentUserAsync(CurrentUserId);
        if (result == null)
        {
            return ErrorResponse(401, "Phiên đăng nhập không hợp lệ hoặc tài khoản không tồn tại.");
        }

        return SuccessResponse(result, "Current user retrieved successfully");
    }
    
    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request)
    {
        try
        {
            Logger.LogInformation("Registering new user, username: {Username}, email: {Email}.", request.Username, request.Email);
            var result = await _authService.RegisterAsync(request);
            Logger.LogInformation("Registering user successful, username: {Username}, email: {Email}.", result.Username, result.Email);
            return CreatedResponse(result, "Registration successful");
        }
        catch (AuthRegistrationException ex)
        {
            Logger.LogWarning("Registration rejected: {Reason}", ex.Message);
            return ErrorResponse(ex.StatusCode, ex.Message);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Registration failed for email: {Email}.", request.Email);
            return ErrorResponse(500, "Không thể tạo tài khoản. Vui lòng thử lại.");
        }
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginRequest request)
    {
        try
        {
            Logger.LogInformation($"User login attempt, email: {request.Email}.");
            var result = await _authService.LoginAsync(request);
            Logger.LogInformation($"User login successful, email: {request.Email}.");
            return SuccessResponse(result, "Login successful");
        }
        catch (InvalidOperationException ex)
        {
            Logger.LogWarning(ex, "Password login is not available for email: {Email}.", request.Email);
            return BadRequestResponse("Tài khoản này chưa có mật khẩu nội bộ hoặc được tạo bằng đăng nhập ngoài.", [ex.Message]);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Login failed for email: {Email}.", request.Email);
            return BadRequestResponse("Email hoặc mật khẩu không đúng.", [ex.Message]);
        }
    }
    
    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RefreshTokenRequest? request = null)
    {
        Logger.LogInformation("User logout attempt.");

        if (CurrentUserId == Guid.Empty)
        {
            return ErrorResponse(401, "Phiên đăng nhập không hợp lệ.");
        }

        var authorizationHeader = Request.Headers.Authorization.FirstOrDefault();
        if (!AuthenticationHeaderValue.TryParse(authorizationHeader, out var header)
            || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(header.Parameter))
        {
            return BadRequestResponse("Access token is required for logout");
        }

        var accessToken = header.Parameter.Trim();
        await _authService.LogoutAsync(accessToken, CurrentUserId, request?.RefreshToken);

        Logger.LogInformation("User logout successful.");
        return SuccessResponse<object?>(null, "Logout successful");
    }

    [HttpPost("google-login")]
    public async Task<IActionResult> GoogleLogin(
        [FromBody] ExternalAuthRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            Logger.LogInformation("Google login attempt.");

            var validator = HttpContext.RequestServices.GetRequiredService<IExternalAuthValidator>();
            var identity = await validator.ValidateAsync(ExternalAuthProvider.Google, request.AccessToken, cancellationToken);
            var result = await _authService.ExternalLoginAsync(identity);

            Logger.LogInformation("Google login successful for user {UserId}.", result.Id);
            return SuccessResponse(result, "Google login successful");
        }
        catch (ExternalAuthException ex)
        {
            Logger.LogWarning("Google login rejected: {Reason}", ex.Message);
            return ErrorResponse(ex.StatusCode, ex.Message);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Google login failed.");
            return ErrorResponse(500, "Không thể đăng nhập bằng Google. Vui lòng thử lại.");
        }
    }
    
    [HttpPost("facebook-login")]
    public async Task<IActionResult> FacebookLogin(
        [FromBody] ExternalAuthRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            Logger.LogInformation("Facebook login attempt.");

            var validator = HttpContext.RequestServices.GetRequiredService<IExternalAuthValidator>();
            var identity = await validator.ValidateAsync(ExternalAuthProvider.Facebook, request.AccessToken, cancellationToken);
            var result = await _authService.ExternalLoginAsync(identity);

            Logger.LogInformation("Facebook login successful for user {UserId}.", result.Id);
            return SuccessResponse(result, "Facebook login successful");
        }
        catch (ExternalAuthException ex)
        {
            Logger.LogWarning("Facebook login rejected: {Reason}", ex.Message);
            return ErrorResponse(ex.StatusCode, ex.Message);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Facebook login failed.");
            return ErrorResponse(500, "Không thể đăng nhập bằng Facebook. Vui lòng thử lại.");
        }
    }
    
    [HttpPost("refresh-token")]
    public async Task<IActionResult> RefreshToken([FromBody] RefreshTokenRequest? request)
    {
        Logger.LogInformation("Refresh token attempt.");

        if (request == null || string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            return BadRequestResponse("Refresh token is required.");
        }

        try
        {
            var result = await _authService.RefreshTokenAsync(request.RefreshToken);

            Logger.LogInformation("Refresh token successful.");
            return SuccessResponse(result, "Refresh token successful");
        }
        catch (AuthSessionException ex)
        {
            Logger.LogWarning("Refresh token rejected: {Reason}", ex.Message);
            return ErrorResponse(ex.StatusCode, ex.Message);
        }
    }
}
