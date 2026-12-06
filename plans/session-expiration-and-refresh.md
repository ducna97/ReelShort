# Session Expiration, Validation, Auto-Refresh, and Logout

Status: READY

## Problem Statement and Desired Outcome

Previously, after logging in (via email/password, Google, or Facebook), `ReelShort.Web` persisted the returned `User` payload into `localStorage` (`reelshort_user`) and blindly initialized React `user` state from it on every reload. The frontend never validated JWT expiration or session validity with the backend, never refreshed expired access tokens via `POST /api/auth/refresh-token`, and never called `POST /api/auth/logout` on logout. As a result:

- Users remained shown as logged in indefinitely in the UI even after the 15-minute JWT expired, the 7-day refresh token expired, or the session was revoked.
- Logging out only cleared `localStorage`, leaving the access token un-blacklisted in Redis and the 7-day refresh token active in PostgreSQL.
- Backend `POST /api/auth/refresh-token` threw unhandled generic `Exception` instances for expired, revoked, or missing refresh tokens, causing `RequestResponseMiddleware` to return HTTP `500` instead of `401`.

**Desired outcome:** Implement a complete, standards-compliant Access + Refresh Token session lifecycle across backend and frontend:

- Access tokens remain short-lived per `JwtSettings:ExpiryMinutes` (15 minutes, `ClockSkew = TimeSpan.Zero`).
- Refresh tokens remain valid for 7 days with server-side rotation on refresh.
- On app startup and whenever an authenticated request returns `401`, the frontend validates/refreshes the session automatically using the refresh token so valid sessions stay alive seamlessly up to 7 days without forcing re-login.
- The frontend only forces logout and clears `localStorage` when session validation/refresh fails definitively (expired, revoked, invalid, or missing refresh token, or deleted user), never blindly trusting stale `localStorage` data and never falsely wiping valid sessions on transient network/5xx errors.
- Logging out revokes the session on the backend via `POST /api/auth/logout` while always clearing client state safely even if offline or if the access token has already expired.

---

## Scope

### In scope

1. **Backend session validation endpoint (`GET /api/auth/me`)**
   - Protected by `[Authorize]` (validates JWT signature, issuer, audience, lifetime, and Redis blacklist via `TokenBlacklistMiddleware`).
   - Resolves `CurrentUserId` from JWT claims, fetches the user from PostgreSQL, and returns a clean user profile DTO (`CurrentUserResponse`) without secrets or tokens.
   - Returns HTTP `401` if `CurrentUserId == Guid.Empty` or the user record no longer exists.
2. **Backend refresh-token error semantics & Bearer header parsing**
   - Return HTTP `401` (via `ErrorResponse(401, ...)`) instead of `500` from `POST /api/auth/refresh-token` when a refresh token is missing/not found, expired, revoked, or its user no longer exists.
   - Guard `AuthController.Logout` against `CurrentUserId == Guid.Empty`, allow optional empty body (`EmptyBodyBehavior.Allow`), and parse `Authorization: Bearer <token>` safely (case-insensitive scheme, trimmed token) in both `AuthController.Logout` and `TokenBlacklistMiddleware`.
3. **Frontend session storage, startup validation, 401 auto-refresh, and logout**
   - Centralize `reelshort_user` storage/parsing, session epoch tracking, and session event notifications in `ReelShort.Web/src/features/auth/session.ts`.
   - Centralize authenticated HTTP calls, single-flight refresh deduplication, `GET /api/auth/me`, `POST /api/auth/refresh-token`, and `POST /api/auth/logout` in `ReelShort.Web/src/api.ts`.
   - Validate stored sessions on startup in `App.tsx` without flashing stale logged-in UI; handle expired access tokens seamlessly via auto-refresh; keep multi-tab sessions synchronized (`storage` event) and revalidate expired long-idle tabs on return (`visibilitychange`).
   - Connect frontend logout to `POST /api/auth/logout` (including best-effort revocation when the access token is already expired while a refresh token exists) and always clear local state cleanly.

### Out of scope

- Migrating token storage from `localStorage` to HttpOnly cookies or changing OAuth/social login flows (`AuthModal.tsx` / `socialAuth.ts`).
- Changing `JwtSettings:ExpiryMinutes` (15 min) or refresh token lifetime (7 days) or modifying database schema / EF Core migrations.
- Modifying `AuthService.RegisterAsync` (currently sets legacy `Token` field, and `AuthModal.tsx` redirects to login rather than auto-logging in) or removing the legacy `AuthResponse.Token` property.
- Modifying `AuthService.LoginAsync` exception handling or unrelated UI screens (`Feed.tsx`, `Profile.tsx`, `MobileNav.tsx`).
- Adding global "logout from all devices" functionality or session management UI.

---

## Relevant Current Behavior and Repository Constraints

- **Backend architecture (`AGENTS.md`)**:
  - Dependency direction: `Domain` <- `Application` <- `Infrastructure` <- `API`.
  - Keep controllers thin (`AuthController.cs`), business logic in Application services (`AuthService.cs`), persistence in Infrastructure (`IRepository<T>`).
  - Return responses via `BaseControllerAPI` helpers (`SuccessResponse`, `ErrorResponse`, `BadRequestResponse`) producing `ApiResponse<T>`.
  - Never log passwords, JWTs, refresh tokens, OAuth tokens, secrets, or raw auth bodies. (`RequestResponseMiddleware` already skips body logging for paths starting with `/api/auth`.)
- **Existing JWT & blacklist pipeline**:
  - `ServiceExtensions.cs` configures `JwtBearer` with `ValidateIssuer = true`, `ValidateAudience = true`, `ValidateLifetime = true`, `ValidateIssuerSigningKey = true`, `ClockSkew = TimeSpan.Zero`.
  - `PipelineExtensions.cs` runs: `RequestResponseMiddleware` -> `UseCors` -> `UseAuthentication` -> `TokenBlacklistMiddleware` -> `UseAuthorization` -> `MapControllers`.
  - `TokenBlacklistMiddleware` intercepts **any** request carrying an `Authorization` header (even anonymous routes) and returns `401` if the token is in Redis (`blacklist:<token>`). Therefore, frontend public auth endpoints (`/login`, `/register`, `/google-login`, `/facebook-login`, `/refresh-token`) must **never** send an `Authorization` header.
  - `TokenBlacklistMiddleware` and `AuthController.Logout` currently extract tokens via `.Replace("Bearer ", "")` (case-sensitive and un-trimmed).
- **Existing refresh token behavior (`AuthService.cs`)**:
  - `LoginAsync`, `ExternalLoginAsync`, and `RefreshTokenAsync` all return `AuthResponse` with `Id`, `Username`, `Email`, `AvatarUrl`, `AccessToken`, `RefreshToken`, and `RefreshTokenExpiryTime` (7 days UTC).
  - Refresh tokens are stored as SHA-256 hex hashes (`RefreshTokens.TokenHash`) and **rotated** on every `RefreshTokenAsync` call (the old token is marked `IsRevoked = true` and `ReplacedByTokenHash` is set).
  - **Bug in current code**: `RefreshTokenAsync` throws generic `Exception` when the token is not found, expired/revoked, or the user is missing, and its `catch (Exception)` re-wraps it in `new Exception(...)`. `AuthController.RefreshToken` does not catch it, so `RequestResponseMiddleware` turns invalid/expired refresh tokens into HTTP `500`.
- **Existing frontend behavior (`ReelShort.Web`)**:
  - React 19 with `<StrictMode>` enabled in `src/main.tsx` (effects double-invoke in development).
  - `tsconfig.json` has `strict: false`, Vite 7 build, Prettier formatting (`format:check`).
  - User-facing UI messages must be in Vietnamese.
  - `App.tsx` currently initializes `user` synchronously from `JSON.parse(localStorage.getItem('reelshort_user'))` and `logout()` only removes the key locally.
- **No automated test project currently exists** in `ReelShort.slnx` or `ReelShort.Web/package.json`.

---

## Observable Acceptance Criteria and Important Edge Cases

### Acceptance Criteria

1. **`GET /api/auth/me` contract and enforcement**:
   - With a valid, unexpired, non-blacklisted Bearer access token for an existing user, returns HTTP `200` with `ApiResponse<CurrentUserResponse>` containing `{ id, username, email, displayName, avatarUrl }` and no password hash or tokens.
   - With missing, malformed, wrong-signature, expired (>15 min), or Redis-blacklisted Bearer token, returns HTTP `401`.
   - With a valid JWT whose `NameIdentifier` claim is missing/invalid or whose user was deleted from PostgreSQL, returns HTTP `401`.
2. **`POST /api/auth/refresh-token` error semantics**:
   - With a valid, active refresh token, returns HTTP `200` with rotated `AccessToken`, `RefreshToken`, `RefreshTokenExpiryTime`, and fresh user fields (revoking the previous refresh token).
   - With an empty/whitespace `refreshToken`, returns HTTP `400`.
   - With a non-existent, expired (>7 days), or already revoked refresh token (or deleted user), returns HTTP `401` (`ApiResponse` with `success: false`, `statusCode: 401`) rather than HTTP `500`, without logging the token value.
3. **Frontend startup session validation & seamless refresh**:
   - When `localStorage` has no `reelshort_user` entry, the app renders immediately in logged-out state with no `/api/auth/me` or `/api/auth/refresh-token` network call and no loading flash.
   - When `localStorage` has corrupt JSON, a non-object value, or an object missing both `accessToken` and `refreshToken`, the app immediately clears the bad entry and renders logged-out without crashing or making useless API calls.
   - When `localStorage` has a valid unexpired `accessToken`, startup calls `GET /api/auth/me`, merges fresh profile fields with stored tokens (without erasing `accessToken`/`refreshToken`), updates `localStorage`, and displays the verified user.
   - When `localStorage` has an expired or blacklisted `accessToken` and a valid `refreshToken` (within 7 days), startup receives `401` from `/me`, automatically calls `POST /api/auth/refresh-token`, persists the rotated tokens, retries `GET /api/auth/me`, and keeps the user logged in seamlessly.
   - When `localStorage` has an expired/blacklisted `accessToken` and a missing, expired (>7 days), or revoked `refreshToken`, startup clears `reelshort_user` and renders logged-out without auto-opening `AuthModal` (public feed remains browsable).
   - While startup validation is running for a stored session, `Sidebar` does not flash stale logged-in user info or prematurely flash the logged-out CTA (shows a brief checking indicator instead).
4. **Authenticated request 401 auto-refresh & single-flight deduplication**:
   - Any request sent through `authenticatedFetch` attaches `Authorization: Bearer <accessToken>`, automatically refreshes once on `401`, persists the rotated tokens, notifies `App` state, and retries the original request once.
   - Concurrent `401` responses in the same tab coalesce onto a single in-flight `POST /api/auth/refresh-token` request so refresh token rotation does not invalidate parallel requests.
   - In React 19 `<StrictMode>` development double-mount, startup refresh is not aborted mid-flight and rotated refresh tokens are never lost.
5. **Transient network/5xx errors vs definitive auth failures**:
   - If the backend is temporarily unreachable (network error) or returns `5xx` during startup validation, the frontend does **not** wipe `localStorage` (preserving the 7-day refresh token for recovery on reload) and does **not** blindly mark the unverified `localStorage` entry as actively logged in (`user` stays `null`).
   - During an already-verified session, a non-401 network/5xx error does not log the user out or clear `localStorage`.
6. **Frontend & backend logout**:
   - Clicking "Đăng xuất" immediately bumps the session epoch, clears `reelshort_user`, resets `user` to `null` and `page` to `'home'`, and calls `POST /api/auth/logout` with `Authorization: Bearer <accessToken>` and `{ refreshToken }`.
   - After logout with a valid token, reusing the old access token on `GET /api/auth/me` returns `401` (Redis blacklist) and reusing the old refresh token on `POST /api/auth/refresh-token` returns `401` (DB `IsRevoked = true`).
   - Clicking "Đăng xuất" when the access token is already expired (>15 min) while the refresh token is still valid still clears client state immediately and performs best-effort server revocation (standalone refresh-then-logout without re-persisting to `localStorage`) so the refresh token does not remain orphaned in PostgreSQL.
   - Clicking "Đăng xuất" while offline or when `/api/auth/logout` fails still clears client state cleanly with no uncaught error.
7. **Race conditions, multi-tab sync, and long-idle tabs**:
   - If the user logs out or completes a fresh login while an older `/me` or `/refresh-token` request is in-flight, the stale response is ignored (session epoch guard) and cannot overwrite the newer state or resurrect a logged-out session.
   - Logging out or refreshing/logging in from one browser tab syncs `user` state in other open tabs via `window` `storage` events.
   - Returning to a tab (`visibilitychange` -> `'visible'`) whose stored access token JWT `exp` is expired or within 60 seconds triggers background revalidation (`getCurrentUser`), seamlessly refreshing if within 7 days or logging out if expired/revoked.

### Important Edge Cases

- **Merging `/me` response with stored tokens**: `GET /api/auth/me` intentionally omits `accessToken`, `refreshToken`, and `refreshTokenExpiryTime`. Saving its response directly to `localStorage` would destroy tokens. Always merge `/me` fields into the latest stored session object.
- **Cross-tab refresh race**: If Tab A and Tab B call `POST /api/auth/refresh-token` simultaneously with the same `refreshToken`, Tab A rotates it and writes `RT2` to `localStorage`, while Tab B gets `401` for `RT1`. Before clearing storage on refresh `401`, Tab B checks whether `localStorage` now holds a different `refreshToken`; if so, it adopts the updated session instead of logging out.
- **Legacy `localStorage` entry with `accessToken` only (no `refreshToken`)**: Startup validates via `GET /api/auth/me`; if valid (`200`), keeps working until the access token expires; if `401`, immediately clears session because no refresh token exists.
- **Partial `localStorage` entry with `refreshToken` only (no `accessToken`)**: Startup refreshes via `POST /api/auth/refresh-token`, then validates/returns the fresh user session.
- **Manual login after transient offline startup**: `saveUser` bumps the session epoch and writes the new session, overriding any previous unverified/stale state.
- **In-flight refresh superseded by logout**: If a refresh completes after `logout()` bumped the epoch, do not persist the returned tokens; optionally fire best-effort `logoutSession` on the newly minted pair so it is also revoked server-side.

---

## Selected Solution and Meaningful Trade-Offs

1. **Dedicated `AuthSessionException` (401) in Application layer**:
   - Parallels existing `ExternalAuthException` in `ReelShort.Application/Common/Exceptions/`.
   - Avoids overloading generic `Exception` or BCL `UnauthorizedAccessException` (which could accidentally mask filesystem/OS errors).
   - Lets `AuthController.RefreshToken` return `401` cleanly for invalid/expired/revoked tokens while preserving `500` for genuine infrastructure failures.
2. **Dedicated `CurrentUserResponse` DTO for `GET /api/auth/me`**:
   - Keeps `/me` read-only and token-free rather than reusing `AuthResponse` (which carries empty token strings and couples profile reads to token issuance).
3. **Server-first startup validation (`GET /api/auth/me` -> 401 -> `POST /api/auth/refresh-token` -> retry `/me`)**:
   - Avoids relying on client system clock to decide token expiry on startup (client clock skew could otherwise cause unnecessary refresh token rotations on every reload).
   - Catches Redis-blacklisted access tokens immediately.
   - Exercises the exact same 401-refresh-retry code path used by all authenticated API calls.
   - Client-side JWT `exp` decoding is used **only** as a low-noise trigger hint on `visibilitychange` (to avoid calling `/me` on every quick tab switch when the token still has >60s left), never as a trust decision.
4. **Immediate client clear + best-effort server revocation on logout (with expired-AT fallback)**:
   - Keeps `POST /api/auth/logout` strictly `[Authorize]` (preserving existing security boundary).
   - Clearing local state immediately gives instant UI feedback and prevents double-clicks or hanging UI if the backend is slow/offline.
   - If `POST /api/auth/logout` returns `401` because the 15-minute access token expired while the 7-day refresh token is still active, one standalone `POST /api/auth/refresh-token` + `POST /api/auth/logout` revokes both the old and rotated tokens without ever writing back to `localStorage`.
5. **Non-abortable single-flight `refreshSession` + session epoch**:
   - Essential because the backend rotates refresh tokens on every refresh and `ReelShort.Web/src/main.tsx` uses React 19 `<StrictMode>`. Aborting a refresh request mid-flight would drop the newly rotated token while leaving the old token revoked in PostgreSQL.
6. **Preserve `localStorage` on transient startup network/5xx error while keeping `user = null`**:
   - Trade-off: an offline user is not shown as logged in (preventing stale/expired sessions from falsely appearing active), yet their 7-day refresh token is preserved so reloading once the backend recovers restores the session automatically.

---

## Ordered, File-Specific Implementation Steps

### Step 1: Add `AuthSessionException`
- **Create** `ReelShort.Application/Common/Exceptions/AuthSessionException.cs`
  - Define `public sealed class AuthSessionException : Exception` with `public int StatusCode { get; }` and constructor `(string message, int statusCode = 401)`.

### Step 2: Add `CurrentUserResponse` DTO
- **Create** `ReelShort.Application/DTOs/Auth/CurrentUserResponse.cs`
  - Define `public class CurrentUserResponse` with properties:
    - `public Guid Id { get; set; }`
    - `public string Username { get; set; } = string.Empty;`
    - `public string Email { get; set; } = string.Empty;`
    - `public string? DisplayName { get; set; }`
    - `public string AvatarUrl { get; set; } = string.Empty;`

### Step 3: Extend `IAuthService`
- **Update** `ReelShort.Application/Interfaces/IAuthService.cs`
  - Add `Task<CurrentUserResponse?> GetCurrentUserAsync(Guid userId);`

### Step 4: Implement `GetCurrentUserAsync` and fix `RefreshTokenAsync` error handling in `AuthService`
- **Update** `ReelShort.Application/Services/AuthService.cs`
  - Implement `GetCurrentUserAsync(Guid userId)`:
    - Query `var user = await _userRepository.GetByIdAsync(userId);` (no-tracking default).
    - Return `null` if `user == null`.
    - Return mapped `CurrentUserResponse` (`AvatarUrl = user.AvatarUrl ?? string.Empty`).
  - Update `RefreshTokenAsync(string refreshToken)`:
    - Replace `throw new Exception(...)` for `existingRefreshToken == null`, `!existingRefreshToken.IsActive`, and `user == null` with `throw new AuthSessionException(...)` (401) and change those log calls from `LogError` to `LogWarning` (never logging the token).
    - Add `catch (AuthSessionException) { throw; }` before `catch (Exception ex)` so 401 session errors are not wrapped in generic `Exception`.

### Step 5: Harden Bearer token extraction in `TokenBlacklistMiddleware`
- **Update** `ReelShort.API/Middlewares/TokenBlacklistMiddleware.cs`
  - Parse `context.Request.Headers.Authorization.FirstOrDefault()` using `AuthenticationHeaderValue.TryParse` (checking `Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)` and `!string.IsNullOrWhiteSpace(header.Parameter)`), using `header.Parameter.Trim()` for `IsBlacklistedAsync`.

### Step 6: Add `GET /api/auth/me` and update `RefreshToken` / `Logout` in `AuthController`
- **Update** `ReelShort.API/Controllers/AuthController.cs`
  - Add `[HttpGet("me")] [Authorize] public async Task<IActionResult> Me()`:
    - If `CurrentUserId == Guid.Empty`, return `ErrorResponse(401, "Phiên đăng nhập không hợp lệ.")`.
    - Call `var result = await _authService.GetCurrentUserAsync(CurrentUserId);`.
    - If `result == null`, return `ErrorResponse(401, "Phiên đăng nhập không hợp lệ hoặc tài khoản không tồn tại.")`.
    - Return `SuccessResponse(result, "Current user retrieved successfully")`.
  - Update `RefreshToken([FromBody] RefreshTokenRequest? request)`:
    - Guard `request == null || string.IsNullOrWhiteSpace(request.RefreshToken)` -> `return BadRequestResponse("Refresh token is required.");`.
    - Wrap `_authService.RefreshTokenAsync(request.RefreshToken)` in `try / catch (AuthSessionException ex)`: log warning without token and `return ErrorResponse(ex.StatusCode, ex.Message);` (401).
  - Update `Logout([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RefreshTokenRequest? request = null)`:
    - Guard `if (CurrentUserId == Guid.Empty) return ErrorResponse(401, "Phiên đăng nhập không hợp lệ.");`.
    - Extract Bearer token using `AuthenticationHeaderValue.TryParse` (case-insensitive `"Bearer"` scheme + trimmed parameter) instead of `.Replace("Bearer ", "")`.

### Step 7: Update frontend types
- **Update** `ReelShort.Web/src/types.ts`
  - Add `CurrentUser` interface (`id`, `username`, `email`, `displayName?`, `avatarUrl?`).
  - Add optional `displayName?: string` and `refreshTokenExpiryTime?: string` to `User`.

### Step 8: Add centralized frontend session storage & event module
- **Create** `ReelShort.Web/src/features/auth/session.ts`
  - Export `STORAGE_KEY = 'reelshort_user'`.
  - Implement and export:
    - `readStoredSession(): User | null`: safely reads and parses `localStorage.getItem(STORAGE_KEY)`; validates it is a non-null plain object with at least one non-empty string `accessToken` or `refreshToken`; if malformed/invalid, clears the key and returns `null`.
    - `writeStoredSession(user: User): void`: writes JSON to `localStorage`.
    - `mergeUserProfileIntoSession(profile: CurrentUser): User | null`: reads the latest stored session, merges `id`, `username`, `email`, `displayName`, `avatarUrl` while preserving `accessToken`, `refreshToken`, `refreshTokenExpiryTime`, writes back, and returns the merged `User` (returns `null` if no stored session remains).
    - `clearStoredSession(): void`: removes `STORAGE_KEY`.
    - `getSessionEpoch(): number` and `bumpSessionEpoch(): number`: monotonically increasing counter to invalidate stale in-flight validation/refresh responses after manual login/logout.
    - `subscribeSessionEvents(listeners: { onUpdated?: (user: User) => void; onExpired?: () => void }): () => void` and internal emit helpers `notifySessionUpdated(user)` / `notifySessionExpired()`.
    - `isJwtExpiredOrExpiringSoon(token?: string, bufferSeconds = 60): boolean`: safely decodes Base64URL JWT payload `exp` (returns `true` if missing/unparseable or `exp * 1000 <= Date.now() + bufferSeconds * 1000`), used strictly as a client-side trigger hint for `visibilitychange`.

### Step 9: Implement authenticated fetch, single-flight refresh, `getCurrentUser`, and `logoutSession` in `api.ts`
- **Update** `ReelShort.Web/src/api.ts`
  - Preserve existing `login`, `register`, `socialLogin` exports and signatures (never send `Authorization` header on these).
  - Export `SessionExpiredError` (extends `Error`) to clearly distinguish definitive auth failures from transient network/5xx errors.
  - Implement module-scoped single-flight `refreshSession(): Promise<User>`:
    - Reuses `inFlightRefresh` promise if already running (does **not** attach component `AbortSignal` so React 19 StrictMode unmount never cancels an active rotation).
    - Captures `epoch = getSessionEpoch()` and `stored = readStoredSession()`; if `!stored?.refreshToken`, clears storage, notifies expired, and throws `SessionExpiredError`.
    - Sends `POST ${API_URL}/auth/refresh-token` with `Content-Type: application/json` and `JSON.stringify({ refreshToken: stored.refreshToken })` (no `Authorization` header).
    - If `response.status === 401 || response.status === 400`:
      - If `getSessionEpoch() !== epoch`, throws `SessionExpiredError` without touching storage (newer login/logout owns storage).
      - Checks `const latest = readStoredSession();` — if `latest?.refreshToken && latest.refreshToken !== stored.refreshToken` (another tab already rotated it), notifies updated with `latest` and returns `latest`.
      - Otherwise calls `clearStoredSession()`, `notifySessionExpired()`, and throws `SessionExpiredError`.
    - If `!response.ok` (e.g., `5xx`): throws a normal `Error` (does **not** clear storage).
    - On `200`: extracts `refreshed: User = payload.data || (payload as User)`.
      - If `getSessionEpoch() !== epoch`: does **not** persist; if `readStoredSession() === null` (logout happened mid-refresh), fires best-effort `void logoutSession({ accessToken: refreshed.accessToken, refreshToken: refreshed.refreshToken })`; throws `SessionExpiredError`.
      - Persists `writeStoredSession(refreshed)`, calls `notifySessionUpdated(refreshed)`, and returns `refreshed`.
  - Implement `authenticatedFetch(path: string, init?: RequestInit): Promise<Response>`:
    - Reads latest session; if neither `accessToken` nor `refreshToken`, clears storage, notifies expired, throws `SessionExpiredError`.
    - If `!session.accessToken && session.refreshToken`, calls `await refreshSession()` first.
    - Attaches `Authorization: Bearer <accessToken>` (merging headers without mutating caller's `init`).
    - Calls `fetch`; if `response.status !== 401`, returns `response`.
    - On `401`: captures `epoch`, if no `refreshToken`, clears storage, notifies expired, throws `SessionExpiredError`; otherwise awaits `refreshSession()`.
    - Retries `fetch` **once** with the new `accessToken`.
    - If the retried response is still `401` and `getSessionEpoch() === epoch`: calls `clearStoredSession()`, `notifySessionExpired()`, throws `SessionExpiredError`.
    - Returns retried `response`.
  - Export `getCurrentUser(): Promise<User>`:
    - Captures `epoch = getSessionEpoch()`.
    - Calls `authenticatedFetch('/auth/me', { method: 'GET' })`.
    - If `!response.ok`, throws an `Error` with server message or Vietnamese fallback (does not clear storage for 5xx).
    - Parses `CurrentUser` from `payload.data`.
    - If `getSessionEpoch() !== epoch`, throws `SessionExpiredError`.
    - Merges via `mergeUserProfileIntoSession(profile)`; if null, throws `SessionExpiredError`; calls `notifySessionUpdated(merged)` and returns `merged`.
  - Export `logoutSession(tokens: { accessToken?: string; refreshToken?: string }): Promise<void>`:
    - Best-effort with short `AbortController` timeout (e.g. `5000ms`), never modifies `localStorage` and never throws:
      - Helper `postLogout(accessToken, refreshToken, signal)` sends `POST ${API_URL}/auth/logout` with `Authorization: Bearer ${accessToken}`, `Content-Type: application/json`, and `JSON.stringify({ refreshToken: refreshToken ?? '' })`.
      - If `tokens.accessToken` is present: calls `postLogout`; if status is `200`, returns. If status is `401` and `tokens.refreshToken` is present, falls through to standalone refresh-then-logout.
      - Standalone refresh-then-logout (when `accessToken` expired or missing, and `refreshToken` is present): calls `POST ${API_URL}/auth/refresh-token` with `{ refreshToken: tokens.refreshToken }` (no `Authorization` header, no storage writes); if `200` with `{ accessToken: newAT, refreshToken: newRT }`, immediately calls `postLogout(newAT, newRT, signal)`.
      - Catches and ignores all errors; clears timeout in `finally`.

### Step 10: Integrate startup validation, session events, tab sync, and server logout in `App.tsx` and `Sidebar.tsx`
- **Update** `ReelShort.Web/src/App.tsx`:
  - Remove local `STORAGE_KEY` and direct `localStorage` calls; use `session.ts` and `api.ts`.
  - Initialize `user` as `null` (`useState<User | null>(null)`).
  - Initialize `authChecking` as `useState<boolean>(() => Boolean(readStoredSession()))`.
  - Add startup validation `useEffect`:
    - If `!readStoredSession()`, ensure `setAuthChecking(false)` and return immediately (no API calls).
    - Track `let active = true;` and `const epoch = getSessionEpoch();`.
    - Call `getCurrentUser()`:
      - On success: if `active && getSessionEpoch() === epoch`, `setUser(verifiedUser)`.
      - On `SessionExpiredError`: if `active && getSessionEpoch() === epoch`, `setUser(null)`.
      - On transient error: keep `user` as `null` and leave `localStorage` intact.
      - In `finally`: if `active && getSessionEpoch() === epoch`, `setAuthChecking(false)`.
    - Cleanup sets `active = false;` (does **not** abort shared refresh).
  - Subscribe to `subscribeSessionEvents`:
    - `onUpdated: (nextUser) => setUser(nextUser)`
    - `onExpired: () => setUser(null)`
  - Subscribe to `window` `'storage'` event:
    - When `event.key === STORAGE_KEY` (or `event.key === null` from `localStorage.clear()`):
      - `bumpSessionEpoch()`, `setUser(readStoredSession())`, `setAuthChecking(false)`.
  - Subscribe to `document` `'visibilitychange'`:
    - When `document.visibilityState === 'visible'`, if `user` is non-null and `isJwtExpiredOrExpiringSoon(user.accessToken)` is true, fire background `getCurrentUser().catch(() => undefined)` (session events handle both updated tokens and definitive expiration).
  - Update `saveUser(value: User)`:
    - `bumpSessionEpoch()`, `writeStoredSession(value)`, `setUser(value)`, `setAuthChecking(false)`, `setAuthOpen(false)`.
  - Update `logout()`:
    - Snapshot `const snapshot = readStoredSession() ?? user;`.
    - `bumpSessionEpoch()`, `clearStoredSession()`, `setUser(null)`, `setAuthChecking(false)`, `setPage('home')`.
    - If `snapshot?.accessToken || snapshot?.refreshToken`, call `void logoutSession({ accessToken: snapshot.accessToken, refreshToken: snapshot.refreshToken })`.
  - Pass `authChecking={authChecking}` to `<Sidebar ... />`.
- **Update** `ReelShort.Web/src/components/layout/Sidebar.tsx`:
  - Accept `authChecking?: boolean` prop.
  - In `.sidebar-bottom`: if `authChecking` is true, render `<p>Đang kiểm tra phiên đăng nhập...</p>` instead of flashing stale user info or the login CTA.

---

## Test Cases and Validation Commands

### Automated Build, Type, and Format Checks

```bash
dotnet build ReelShort.slnx
npm --prefix ReelShort.Web run build
npm --prefix ReelShort.Web exec -- tsc --noEmit -p tsconfig.json
npm --prefix ReelShort.Web run format:check
```

### Verification & Test Matrix (Manual / HTTP / Live Integration)

Because no automated test project exists yet, verify each case against a running local backend (PostgreSQL + Redis + API on `http://localhost:5234`) and Vite frontend (`http://localhost:5173`), or via focused unit tests if added by Testing/Implementation:

1. **`GET /api/auth/me` — valid access token**: Returns `200`, `data` has `{ id, username, email, displayName, avatarUrl }`, no tokens or `passwordHash`.
2. **`GET /api/auth/me` — no token / malformed token / expired token / blacklisted token**: Returns `401`.
3. **`GET /api/auth/me` — deleted user (or invalid `NameIdentifier` claim)**: Returns `401`.
4. **`POST /api/auth/refresh-token` — valid token**: Returns `200` with new `accessToken` and new `refreshToken`; DB row for old token has `IsRevoked = true` and `ReplacedByTokenHash` set.
5. **`POST /api/auth/refresh-token` — empty token**: Returns `400`.
6. **`POST /api/auth/refresh-token` — unknown, revoked, or expired token**: Returns `401` (not `500`), and API logs contain no raw refresh token.
7. **Startup with empty `localStorage`**: Immediate logged-out UI, zero network requests to `/api/auth/me` or `/api/auth/refresh-token`.
8. **Startup with corrupt / partial `localStorage`**: Corrupt JSON or `{ "username": "fake" }` is cleared immediately; app renders logged-out with zero errors.
9. **Startup with valid `accessToken`**: Calls `GET /api/auth/me` once, preserves `accessToken`/`refreshToken` in `localStorage`, shows verified user in `Sidebar`/`Profile`.
10. **Startup with expired `accessToken` + valid `refreshToken`**: `/me` returns `401` -> single `POST /api/auth/refresh-token` (`200`) -> `localStorage` updated with rotated tokens -> retry `/me` (`200`) -> user stays logged in seamlessly (verify in React StrictMode dev server that only one refresh call is sent and rotated token is persisted).
11. **Startup with expired `accessToken` + expired/revoked/missing `refreshToken`**: `/me` (`401`) -> `/refresh-token` (`401`, or skipped if missing) -> `localStorage` cleared -> user shown logged-out without auto-opening `AuthModal`.
12. **Startup with backend offline / unreachable**: `localStorage` is **preserved** (not deleted), `user` is `null` (not falsely shown as "Đang hoạt động"); once backend restarts and page reloads, session restores automatically.
13. **Logout with valid `accessToken`**: UI logs out immediately, `localStorage` cleared, `POST /api/auth/logout` returns `200`, old `accessToken` now returns `401` on `/me` (Redis blacklisted), old `refreshToken` now returns `401` on `/refresh-token` (DB revoked).
14. **Logout with expired `accessToken` + valid `refreshToken`**: UI logs out immediately, `localStorage` stays cleared, fallback refresh-then-logout revokes tokens server-side so old `refreshToken` returns `401` on `/refresh-token`.
15. **Logout while backend is offline**: UI logs out immediately, `localStorage` cleared, no unhandled promise rejection.
16. **Multi-tab sync & idle tab return**: Logging out in Tab A logs out Tab B immediately via `storage` event; switching back to an idle tab after access token expiry triggers revalidation and refreshes (within 7 days) or logs out (if expired/revoked).

---

## Risks, Assumptions, and Compatibility Notes

- **Redis dependency**: `TokenBlacklistMiddleware` queries Redis on every request with a Bearer token; if Redis is down, `GET /api/auth/me` and `POST /api/auth/logout` will fail with `500` (existing fail-closed behavior). The frontend treats `5xx` as transient and will not erase `localStorage` during a Redis outage.
- **No database migration required**: `Users` and `RefreshTokens` tables already have all needed columns (`TokenHash`, `ExpiresAt`, `IsRevoked`, `RevokedAt`, `ReplacedByTokenHash`).
- **Backward compatibility**:
  - Existing `POST /api/auth/login`, `POST /api/auth/register`, `POST /api/auth/google-login`, `POST /api/auth/facebook-login`, `POST /api/auth/refresh-token`, and `POST /api/auth/logout` routes and success response envelopes remain unchanged.
  - Existing `reelshort_user` entries saved before this change (containing `accessToken` and `refreshToken`) work seamlessly on upgrade; older entries missing both tokens are safely cleared.
- **Security / logging**: Never log access tokens or refresh tokens on backend or frontend (`console.log` / `ILogger`). `RequestResponseMiddleware` already omits request/response body logging for `/api/auth/*`.
- **Rollback**: Changes are additive and isolated to auth endpoints/middleware and frontend auth/session wiring with no schema changes, so rollback is a clean revert without data migration.
