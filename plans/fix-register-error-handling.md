# Fix registration duplicate-conflict error handling

Status: READY

## Problem statement and desired outcome

When a user attempts to register with an email (or username) that already exists, the frontend currently displays a generic server error (`"An internal server error occurred."`) instead of a specific Vietnamese message explaining the conflict.

Desired outcome:
- Registration conflicts (duplicate email or duplicate username, including case differences, leading/trailing whitespace, and concurrent DB unique-index races) return a structured HTTP `409 Conflict` `ApiResponse` containing a clear Vietnamese user-facing `message`.
- Unexpected server errors during registration are logged with full exception details and return a safe HTTP `500` Vietnamese fallback message without leaking internal exception messages or stack traces.
- `AuthModal.tsx` displays the specific Vietnamese message in error styling (`.notice`, not `.notice success`) and preserves form state so the user can correct their input.

## Root cause analysis

Tracing the current registration error path across all layers:

1. `ReelShort.Application/Services/AuthService.cs` (`RegisterAsync`, lines 33–91):
   - Checks duplicates using exact, untrimmed, case-sensitive comparisons (`u.Email == request.Email` and `u.Username == request.Username`), unlike `ExternalLoginAsync` which checks `u.Email.ToUpper() == normalizedEmail`.
   - Throws generic `new Exception("Email already exists.")` / `new Exception("Username already exists.")` instead of a typed application exception with an HTTP status code.
   - Its `catch (Exception ex)` block (lines 86–90) catches and re-wraps those conflict exceptions into `new Exception($"[RegisterAsync] An error occurred during registration: {ex.Message}")`, discarding the original type and stack trace.
2. `ReelShort.API/Controllers/AuthController.cs` (`Register`, lines 40–47):
   - Has no `try/catch` to map expected registration exceptions to 4xx `ErrorResponse(...)` calls (unlike `GoogleLogin`, `FacebookLogin`, and `RefreshToken`).
3. `ReelShort.API/Middlewares/RequestResponseMiddleware.cs` (lines 82–109):
   - Catches the unhandled exception and returns HTTP `500` with `message: "An internal server error occurred."`.
4. `ReelShort.Web/src/api.ts` (`register`, lines 57–71) & `ReelShort.Web/src/features/auth/AuthModal.tsx` (lines 197–220):
   - `api.ts` prioritizes `payload.message` over `payload.errors?.[0]`, so it throws `new Error("An internal server error occurred.")`.
   - `AuthModal.tsx` displays that generic English error string to the user.

## Scope

### In scope
- Introduce typed registration exception (`AuthRegistrationException`) in `ReelShort.Application/Common/Exceptions/`, matching the existing `ExternalAuthException` and `AuthSessionException` pattern.
- Introduce a clean persistence-agnostic `UniqueConstraintException` in `ReelShort.Application/Common/Exceptions/` and translate PostgreSQL unique-violation errors (`23505`) in `ReelShort.Infrastructure/Repositories/Repository.cs` (`SaveChangesAsync`) so `AuthService.RegisterAsync` can handle concurrent duplicate-insert race conditions without adding EF Core/Npgsql dependencies to `ReelShort.Application`.
- Update `AuthService.RegisterAsync` to:
  - Trim `Email` and `Username` (never trim `Password`).
  - Perform case-insensitive duplicate checks using `AnyAsync` (`u.Email.ToUpper() == normalizedEmail`, `u.Username.ToUpper() == normalizedUsername`).
  - Throw `AuthRegistrationException` with HTTP `409` and clear Vietnamese user-facing messages on duplicate email, duplicate username, or `UniqueConstraintException` from `IX_Users_Email` / `IX_Users_Username`.
  - Rethrow `AuthRegistrationException` without wrapping, and log/rethrow unexpected exceptions cleanly without swallowing stack traces.
  - Log expected conflicts at `LogWarning` with structured logging templates (fixing the existing `LogError` and `email: {request.Username}` typo) and never log passwords or tokens.
- Update `AuthController.Register` to catch `AuthRegistrationException` -> `ErrorResponse(ex.StatusCode, ex.Message)` and unexpected `Exception` -> `ErrorResponse(500, "Không thể tạo tài khoản. Vui lòng thử lại.")`, matching `GoogleLogin` / `FacebookLogin`.

### Out of scope
- Changing `LoginAsync`, `LogoutAsync`, `ExternalLoginAsync`, `RefreshTokenAsync`, or `RequestResponseMiddleware.cs`.
- Changing ASP.NET Core default `[ApiController]` `ValidationProblemDetails` formatting for `RegisterRequest` DataAnnotations failures.
- Adding EF Core migrations or changing PostgreSQL unique index definitions (e.g., expression/citext indexes).
- Modifying `AuthResponse` success contract or registration token issuance behavior.
- Modifying frontend code (`ReelShort.Web/src/api.ts`, `AuthModal.tsx`) — already compatible with the `ApiResponse` error envelope (`payload.message`).

## Observable acceptance criteria and edge cases

1. **Duplicate email (exact match)**: `POST /api/auth/register` with an already-registered email returns HTTP `409` with JSON `{ "success": false, "statusCode": 409, "message": "Email này đã được đăng ký. Vui lòng sử dụng email khác hoặc đăng nhập.", "data": null, "errors": null }`.
2. **Duplicate email (different casing or surrounding spaces)**: Registering `"  User@Example.COM  "` when `"user@example.com"` exists returns HTTP `409` with the same duplicate-email message.
3. **Duplicate email owned by external/social account**: Registering locally with an email already created via Google/Facebook login returns HTTP `409` with the duplicate-email message (guiding the user to use another email or sign in).
4. **Duplicate username (exact, case-insensitive, or trimmed)**: Registering with a unique email and an already-existing username (e.g., `"Alice"` when `"alice"` exists) returns HTTP `409` with `"Tên người dùng này đã tồn tại. Vui lòng chọn tên khác."`.
5. **Concurrent registration race condition**: If two concurrent requests pass `AnyAsync` checks and PostgreSQL raises unique violation (`SqlState = 23505`) on `IX_Users_Email` or `IX_Users_Username`, `Repository<T>.SaveChangesAsync` translates it to `UniqueConstraintException` and `RegisterAsync` maps it to HTTP `409` with the corresponding Vietnamese message (or `"Email hoặc tên người dùng đã tồn tại. Vui lòng kiểm tra lại."` if the constraint name is null/unrecognized).
6. **Defensive whitespace guard**: If `AuthService.RegisterAsync` is called directly with null/whitespace `Username` or `Email`, it throws `AuthRegistrationException` with status `400` and a Vietnamese message (`"Vui lòng nhập tên người dùng."` / `"Vui lòng nhập email."`).
7. **Unexpected server failure**: If an unexpected exception occurs (e.g., database unavailable), `AuthController.Register` logs the exception via `Logger.LogError` and returns HTTP `500` with `"Không thể tạo tài khoản. Vui lòng thử lại."` without exposing internal messages or stack traces.
8. **Successful registration preserved**: Valid registration with unique email and username trims `Email` and `Username` before persistence, preserves `Password` as-is (untrimmed), creates the user, and returns HTTP `201 Created` with the existing `ApiResponse<AuthResponse>` shape and `"Registration successful"`.
9. **Frontend UI compatibility**: None of the Vietnamese error messages start with `"Tạo"`, ensuring `AuthModal.tsx:308` (`message.startsWith('Tạo') ? 'notice success' : 'notice'`) renders registration errors with error `.notice` styling, keeps the modal in register mode, and preserves form inputs.
10. **Clean Architecture & security**: `ReelShort.Application` does not reference EF Core or Npgsql; no passwords, hashes, or JWT tokens are logged.

## Relevant current behavior and repository constraints

- **Dependency direction (`AGENTS.md`)**: `ReelShort.Domain` <- `ReelShort.Application` <- `ReelShort.Infrastructure` <- `ReelShort.API`. `ReelShort.Application.csproj` has no EF Core or Npgsql package references; `ReelShort.Infrastructure.csproj` references `Microsoft.EntityFrameworkCore` `10.0.4` and `Npgsql.EntityFrameworkCore.PostgreSQL` `10.0.1`.
- **Existing exception pattern**:
  - `ReelShort.Application/Common/Exceptions/ExternalAuthException.cs`: `public sealed class ExternalAuthException : Exception` with `(string message, int statusCode = 400)` and `public int StatusCode { get; }`.
  - `ReelShort.Application/Common/Exceptions/AuthSessionException.cs`: `public sealed class AuthSessionException : Exception` with `(string message, int statusCode = 401)` and `public int StatusCode { get; }`.
- **Existing DB unique indexes**: `UserConfiguration.cs` and `20260426073051_InitialCreate.cs` define unique indexes `IX_Users_Email` and `IX_Users_Username`.
- **Existing frontend error display**:
  - `ReelShort.Web/src/api.ts:68-69`: `throw new Error(payload.message || payload.errors?.[0] || 'Không thể tạo tài khoản.');`
  - `ReelShort.Web/src/features/auth/AuthModal.tsx:308`: `<div className={message.startsWith('Tạo') ? 'notice success' : 'notice'}>{message}</div>`
- **No automated test project**: `ReelShort.slnx` currently contains only API, Application, Domain, and Infrastructure projects.

## Selected solution and trade-offs

1. **Dedicated `AuthRegistrationException` vs. handling in `RequestResponseMiddleware`**:
   - Chosen: `AuthRegistrationException` caught in `AuthController.Register` (matching `ExternalAuthException` in `GoogleLogin`/`FacebookLogin` and `AuthSessionException` in `RefreshToken`).
   - Trade-off: Keeps middleware generic and unchanged, preserves consistent controller-level auth error handling, and avoids coupling `RequestResponseMiddleware` to Application exceptions.
2. **Translating PostgreSQL `23505` in `Repository<T>.SaveChangesAsync()` into `UniqueConstraintException`**:
   - Chosen: `Repository<T>.SaveChangesAsync()` catches `DbUpdateException` when `InnerException` is `PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }` and throws `UniqueConstraintException(pgEx.ConstraintName, ex)`.
   - Trade-off: Preserves Clean Architecture (no EF Core/Npgsql in `Application`) and preserves the original `DbUpdateException` as `InnerException`. No existing code catches `DbUpdateException`, so other callers retain identical unhandled-500 behavior while `RegisterAsync` cleanly converts race conditions into `409`.
3. **Preserving original email casing on save while checking duplicates case-insensitively**:
   - Chosen: Trim `Email` and `Username`, check uniqueness via `.ToUpper() == normalized`, and store trimmed values without forcing lowercase.
   - Trade-off: Avoids breaking `LoginAsync` (which is out of scope and currently matches `u.Email == request.Email` case-sensitively) if a user registers and logs in with mixed-case email, while preventing duplicate accounts that differ only in casing. Note: PostgreSQL's existing `IX_Users_Email` / `IX_Users_Username` indexes are case-sensitive, so exact concurrent duplicates are enforced by the DB while differing-case concurrent duplicates are mitigated by the case-insensitive pre-check (case-insensitive DB indexes would require a separate schema migration).

## Ordered, file-specific implementation steps

1. **Create `ReelShort.Application/Common/Exceptions/AuthRegistrationException.cs`**
   - Define `public sealed class AuthRegistrationException : Exception` in namespace `ReelShort.Application.Common.Exceptions` with constructor `(string message, int statusCode = 400) : base(message)` and `public int StatusCode { get; }` (matching `ExternalAuthException` and `AuthSessionException`).

2. **Create `ReelShort.Application/Common/Exceptions/UniqueConstraintException.cs`**
   - Define `public sealed class UniqueConstraintException : Exception` in namespace `ReelShort.Application.Common.Exceptions` with constructor `(string? constraintName, Exception innerException) : base("A unique constraint violation occurred.", innerException)` and `public string? ConstraintName { get; }`.

3. **Update `ReelShort.Infrastructure/Repositories/Repository.cs`**
   - Import `Npgsql` and `ReelShort.Application.Common.Exceptions`.
   - In `SaveChangesAsync()`, wrap `await _context.SaveChangesAsync()` in `try/catch`:
     - Catch `DbUpdateException ex when ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pgEx`
     - Throw `new UniqueConstraintException(pgEx.ConstraintName, ex)`.

4. **Update `ReelShort.Application/Services/AuthService.cs` (`RegisterAsync` only)**
   - Define private message constants (or inline constants) for registration conflicts, none starting with `"Tạo"`:
     - Duplicate email: `"Email này đã được đăng ký. Vui lòng sử dụng email khác hoặc đăng nhập."`
     - Duplicate username: `"Tên người dùng này đã tồn tại. Vui lòng chọn tên khác."`
     - Generic unique conflict: `"Email hoặc tên người dùng đã tồn tại. Vui lòng kiểm tra lại."`
   - Before `try`, normalize local variables:
     - `var email = request.Email?.Trim() ?? string.Empty;`
     - `var username = request.Username?.Trim() ?? string.Empty;`
   - Inside `try`:
     - Guard whitespace-only `username` (`"Vui lòng nhập tên người dùng."`, `400`) and `email` (`"Vui lòng nhập email."`, `400`).
     - Log start using structured logging with trimmed `email`.
     - Check email existence case-insensitively with `_userRepository.AnyAsync(u => u.Email.ToUpper() == normalizedEmail)`; if true, log `LogWarning` and throw `new AuthRegistrationException(..., 409)`.
     - Check username existence case-insensitively with `_userRepository.AnyAsync(u => u.Username.ToUpper() == normalizedUsername)`; if true, log `LogWarning` (with `{Username}`, fixing the old `email:` typo) and throw `new AuthRegistrationException(..., 409)`.
     - Construct `User` with trimmed `username` and `email` (`Username`, `Email`, `DisplayName`, `CreatedBy`, `UpdatedBy`), keeping `request.Password` untrimmed when hashing.
     - Persist via `_userRepository.AddAsync(user)` and `_userRepository.SaveChangesAsync()`, generate token, log end, and return `AuthResponse` (preserving existing fields).
   - Replace the `catch` blocks with:
     - `catch (UniqueConstraintException ex)`: log `LogWarning`, map `IX_Users_Email` -> duplicate email `AuthRegistrationException(..., 409)`, `IX_Users_Username` -> duplicate username `AuthRegistrationException(..., 409)`, else generic conflict `AuthRegistrationException(..., 409)`.
     - `catch (AuthRegistrationException) { throw; }`
     - `catch (Exception ex)`: `_logger.LogError(ex, "[RegisterAsync] Registration failed for email: {Email}.", email); throw;`

5. **Update `ReelShort.API/Controllers/AuthController.cs` (`Register` only)**
   - Wrap `Register` body in `try/catch`:
     - Log start and success with structured templates (`{Username}`, `{Email}`), never logging password.
     - `catch (AuthRegistrationException ex)`: `Logger.LogWarning("Registration rejected: {Reason}", ex.Message); return ErrorResponse(ex.StatusCode, ex.Message);`
     - `catch (Exception ex)`: `Logger.LogError(ex, "Registration failed for email: {Email}.", request.Email); return ErrorResponse(500, "Không thể tạo tài khoản. Vui lòng thử lại.");`

## Test cases and validation commands

### Automated / build validation commands
```bash
dotnet build ReelShort.slnx
npm --prefix ReelShort.Web run build
npm --prefix ReelShort.Web run format:check
```

### Static verification checks
```bash
grep -rn "AuthRegistrationException\|UniqueConstraintException" \
  ReelShort.Application ReelShort.Infrastructure ReelShort.API
grep -n "throw new Exception" ReelShort.Application/Services/AuthService.cs
```
Verify:
- `RegisterAsync` no longer contains `throw new Exception(...)`.
- `ReelShort.Application/ReelShort.Application.csproj` has no new EF Core or Npgsql references.
- None of the registration error messages start with `"Tạo"`.

### Behavioral verification test cases (manual / live API when PostgreSQL & Redis are running)
1. **Fresh registration**: `POST /api/auth/register` with new username/email/password -> HTTP `201`, `success: true`, `message: "Registration successful"`, user persisted with trimmed username/email.
2. **Duplicate email (exact)**: Repeat with same email & new username -> HTTP `409`, `success: false`, `statusCode: 409`, `message: "Email này đã được đăng ký. Vui lòng sử dụng email khác hoặc đăng nhập."`.
3. **Duplicate email (case & whitespace)**: Repeat with uppercase/space-padded email & new username -> HTTP `409` with the duplicate-email message.
4. **Duplicate username (exact & different case)**: Repeat with new email & existing username (different casing) -> HTTP `409`, `message: "Tên người dùng này đã tồn tại. Vui lòng chọn tên khác."`.
5. **UI check in `AuthModal`**: Trigger duplicate email and duplicate username in the browser register modal -> red/error `.notice` displays the exact Vietnamese message (not `.notice success`, not `"An internal server error occurred."`), modal remains on register tab, button re-enables.
6. **Concurrent race / `UniqueConstraintException` verification**: Inspect `Repository<T>.SaveChangesAsync` and `AuthService.RegisterAsync` mapping (or run two concurrent identical `POST /api/auth/register` requests against a live local DB) -> one returns `201`, the other returns `409` with the specific duplicate message rather than `500`.

## Risks, assumptions, and compatibility notes

- **PostgreSQL index names**: Constraint mapping relies on EF Core's generated index names `IX_Users_Email` and `IX_Users_Username` (confirmed in `20260426073051_InitialCreate.cs`). If those index names ever change in a future migration, the fallback `409` message (`"Email hoặc tên người dùng đã tồn tại. Vui lòng kiểm tra lại."`) still prevents a `500` regression.
- **Case-insensitive concurrency edge case**: Because PostgreSQL's `IX_Users_Email` and `IX_Users_Username` indexes are case-sensitive, two simultaneous requests differing only in casing could theoretically bypass both the `AnyAsync` pre-check and the DB unique index. Enforcing case-insensitive uniqueness at the DB level would require an EF Core migration (e.g., `citext` or functional `LOWER(...)` unique index), which is intentionally out of scope for this focused fix.
- **API status code compatibility**: `POST /api/auth/register` changes from returning HTTP `500` on duplicate email/username to HTTP `409 Conflict`, which aligns with `POST /api/auth/google-login` and `POST /api/auth/facebook-login` and works directly with `ReelShort.Web/src/api.ts` (`!response.ok` -> `payload.message`).
- **Rollback**: Reverting the 2 new exception files and the focused edits in `Repository.cs`, `AuthService.cs`, and `AuthController.cs` cleanly restores prior behavior with no schema or data migration impact.
