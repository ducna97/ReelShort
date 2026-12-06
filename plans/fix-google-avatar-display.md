# Fix Google Avatar Display After Social Login

Status: `READY`

## Problem Statement & Desired Outcome

After logging in with Google, users see either a blank/broken avatar image or a fallback placeholder instead of their Google profile photo across `Sidebar` and `Profile`.

Three root causes contribute to this:

1. **Missing `referrerPolicy="no-referrer"` and `onError` fallback on avatar `<img>` elements**: Both `Sidebar.tsx` and `Profile.tsx` render `<img src={...} alt="" />` without `referrerPolicy="no-referrer"`. Google avatar URLs (`lh3.googleusercontent.com`) frequently reject requests carrying a `Referer` header (especially from `http://localhost:5173`) with HTTP `403`/`429`. When image loading fails, there is also no `onError` fallback, leaving the avatar blank/broken.
2. **Empty-string `avatarUrl` handling in `Profile.tsx` (and `session.ts`)**: Backend DTOs (`AuthResponse` and `CurrentUserResponse`) serialize a null DB `AvatarUrl` as `""` (`user.AvatarUrl ?? string.Empty`). While `Sidebar.tsx` falls back via `user.avatarUrl || 'https://i.pravatar.cc/80?img=11'`, `Profile.tsx` passes `current.avatarUrl` directly to `<img src={current.avatarUrl} />`, producing `<img src="" />` (broken/blank avatar) whenever a logged-in user has an empty/whitespace `avatarUrl`. Additionally, `mergeUserProfileIntoSession` in `session.ts` uses `profile.avatarUrl ?? latest.avatarUrl`, which lets an empty string `""` from `/api/auth/me` overwrite a non-empty `latest.avatarUrl`.
3. **Stale/empty DB `AvatarUrl` never refreshed on subsequent external logins**: `AuthService.ExternalLoginAsync` only assigns `AvatarUrl = identity.AvatarUrl` inside `if (user == null)` when creating a new user. Returning Google/Facebook users whose DB `AvatarUrl` is `null`, empty, or expired/outdated never have `User.AvatarUrl` synced on subsequent external logins.

**Desired outcome:**
- Google (and Facebook) avatars load reliably in `Sidebar` and `Profile` without `Referer`-induced `403`/`429` failures.
- Empty, whitespace-only, missing, or failed avatar URLs gracefully fall back in both `Sidebar` and `Profile` without broken image icons or infinite `onError` retry loops.
- Returning external-login users receive their latest non-empty provider avatar URL persisted to the database and returned immediately in the login response (as well as subsequent `/api/auth/me` and `/api/auth/refresh-token` responses).

---

## Scope

### In Scope
- Frontend reusable `Avatar` component (`ReelShort.Web/src/components/common/Avatar.tsx`) encapsulating:
  - `referrerPolicy="no-referrer"` on the rendered `<img>`.
  - Trimming/empty-string normalization so `null`, `undefined`, `""`, and whitespace-only URLs fall back immediately.
  - Loop-safe `onError` fallback: primary `src` -> configured `fallbackSrc` -> terminal inline SVG data-URI fallback (offline-safe, zero infinite loop risk).
  - Automatic recovery when `src` changes (e.g., switching accounts or receiving a fresh URL from `/api/auth/me`).
- Updating `ReelShort.Web/src/components/layout/Sidebar.tsx` and `ReelShort.Web/src/features/profile/Profile.tsx` to render user avatars with `Avatar` (and adding explicit `ProfileProps` typing in `Profile.tsx` matching `SidebarProps`).
- Updating `ReelShort.Web/src/features/auth/session.ts` (`mergeUserProfileIntoSession`) so an empty/whitespace `profile.avatarUrl` does not overwrite an existing non-empty `latest.avatarUrl` for the same user, and avatar values are trimmed/normalized.
- Updating `ReelShort.Infrastructure/Services/ExternalAuthValidator.cs` to normalize (`Trim()`, reject blank or non-`http`/`https` URLs) `payload.Picture` (Google) and `profile.Picture?.Data?.Url` (Facebook).
- Updating `ReelShort.Application/Services/AuthService.cs` (`ExternalLoginAsync`) to:
  - Query existing external user with `isTracking: true` (because `Repository<T>.FirstOrDefaultAsync` defaults to `AsNoTracking()`).
  - Normalize `identity.AvatarUrl` on both create and update paths.
  - For an existing user, when the provider supplies a non-empty normalized `AvatarUrl` that differs from `user.AvatarUrl`, update `user.AvatarUrl`, `user.UpdatedAt`, `user.UpdatedBy`, and persist via `_userRepository.UpdateAsync(user)` + `_userRepository.SaveChangesAsync()` before building the auth response.

### Out of Scope
- Modifying `ReelShort.Web/src/features/feed/Feed.tsx` mock creator avatars (`videoData.ts`).
- Modifying CSS in `ReelShort.Web/src/styles.css` (already inspected: `.mini-user img` and `.profile-avatar` have valid dimensions, `border-radius: 50%`, and `object-fit: cover`, and do not hide avatars).
- Changing `DisplayName`, `Email`, or `Username` sync behavior during `ExternalLoginAsync`.
- Implementing custom avatar upload / profile editing ("Chỉnh sửa hồ sơ" remains unchanged).
- Database schema changes or EF Core migrations (`User.AvatarUrl` is already nullable unbounded `text` in PostgreSQL per `UserConfiguration.cs`).
- Changing API response DTO shapes or JSON field names (`AuthResponse.AvatarUrl` and `CurrentUserResponse.AvatarUrl` remain `string`).
- Touching unrelated uncommitted worktree files (preserve all existing user changes in `git status`).

---

## Observable Acceptance Criteria & Edge Cases

### Acceptance Criteria
1. **Google avatar loads on localhost**: After logging in with Google on `http://localhost:5173`, both the Sidebar mini-user avatar and the Profile page avatar render the Google profile picture with `referrerPolicy="no-referrer"` on the `<img>` element, so the browser sends no `Referer` header to `lh3.googleusercontent.com`.
2. **Existing external users get avatar synced**: When an existing Google/Facebook user logs in again and the provider supplies a non-empty valid `http`/`https` avatar URL different from the DB value (including when DB `AvatarUrl` was `null`, `""`, whitespace, or an older URL), `Users.AvatarUrl`, `UpdatedAt`, and `UpdatedBy` are updated in PostgreSQL, the login response returns the updated `avatarUrl`, and subsequent `GET /api/auth/me` and `POST /api/auth/refresh-token` calls return the updated `avatarUrl`.
3. **No unnecessary DB writes when unchanged**: When an existing external user logs in and the provider returns the exact same trimmed `AvatarUrl` already stored in DB, `ExternalLoginAsync` does not invoke `_userRepository.UpdateAsync` or emit an extra `Users` `UPDATE`.
4. **Provider omitting avatar does not erase existing avatar**: When an existing external user already has a non-empty `AvatarUrl` in DB and a subsequent external login supplies `null`, `""`, or whitespace for `AvatarUrl`, the stored `user.AvatarUrl` is preserved.
5. **`Profile.tsx` handles empty/missing `avatarUrl`**: When a logged-in user has `avatarUrl: ""`, `"   "`, or `undefined` (for example, a password-registered user or a social user without a photo), `Profile.tsx` renders the fallback avatar (`https://i.pravatar.cc/180?img=47`) instead of `<img src="" />`.
6. **Broken URLs fall back cleanly without looping**: If a user's `avatarUrl` returns `403`/`404`/`429`/network error, both `Sidebar` and `Profile` switch to their configured fallback image (`https://i.pravatar.cc/80?img=11` / `https://i.pravatar.cc/180?img=47`). If the fallback image also fails (e.g., offline), `Avatar` switches to the inline SVG data-URI fallback and stops triggering further error transitions.
7. **Account switch / session refresh updates rendered avatar**: If a previous avatar URL failed and `user.avatarUrl` later changes to a different non-empty URL (e.g., logout + login with another account, or `/api/auth/me` returning a valid URL), `Avatar` attempts the new URL cleanly without stale error state sticking.
8. **Session merge preserves valid avatar**: In `session.ts`, `mergeUserProfileIntoSession(profile)` uses `profile.avatarUrl.trim()` when non-empty; when `profile.avatarUrl` is `""`/whitespace, it preserves `latest.avatarUrl.trim()` only if `latest.id === profile.id`, otherwise `undefined`.

### Important Edge Cases
- **EF Core `AsNoTracking()` default**: `Repository<T>.FirstOrDefaultAsync` defaults to `isTracking = false`. Calling `FirstOrDefaultAsync(..., isTracking: true)` in `ExternalLoginAsync` matches the existing pattern in `LogoutAsync` and `RefreshTokenAsync` and ensures clean change tracking when updating `user` and subsequently saving a new `RefreshToken` on the same scoped `ApplicationDbContext`.
- **Non-HTTP(S) avatar URLs**: Rejecting non-`http`/`https` absolute URIs (e.g., `javascript:...`, malformed strings) when normalizing provider avatar URLs prevents invalid URLs from being stored in `Users.AvatarUrl`.
- **Whitespace-padded DB values**: Comparing `!string.Equals(user.AvatarUrl, incomingAvatarUrl, StringComparison.Ordinal)` ensures a dirty whitespace-padded DB value is cleaned to the trimmed URL on next login.
- **Primary URL equals fallback URL**: If `trimmedSrc === trimmedFallback` and it fails to load, `Avatar` must skip retrying the same URL and fall directly to the inline SVG fallback.
- **Guest profile view (`user === null`)**: `Profile.tsx` continues showing `@thuytrang` and `https://i.pravatar.cc/180?img=47` (still via `Avatar`, so it also benefits from offline/error fallback).

---

## Relevant Current Behavior & Repository Constraints

- **`ReelShort.Web/src/components/layout/Sidebar.tsx` (line 55)**: Renders `<img src={user.avatarUrl || 'https://i.pravatar.cc/80?img=11'} alt="" />` inside `.mini-user`. CSS selector `.mini-user img` styles any `<img>` child directly (`36x36`, circular, `object-fit: cover`).
- **`ReelShort.Web/src/features/profile/Profile.tsx` (lines 4–10)**: Untyped destructured props `({ user, onLogin })`; computes `const current = user || { username: 'thuytrang', avatarUrl: 'https://i.pravatar.cc/180?img=47' }`; renders `<img className="profile-avatar" src={current.avatarUrl} alt="" />`. Fails when `user` is non-null and `user.avatarUrl` is `""`.
- **`ReelShort.Web/src/features/auth/session.ts` (line 114)**: `avatarUrl: profile.avatarUrl ?? latest.avatarUrl`. Because `CurrentUserResponse.AvatarUrl` defaults to `string.Empty`, `"" ?? latest.avatarUrl` evaluates to `""`.
- **`ReelShort.Web/src/styles.css` (lines 99–104, 317–322, 588–591)**: Avatar rules are clean and do not hide images. Keeping `Avatar` as a plain `<img>` element preserves all existing CSS selectors without stylesheet edits.
- **`ReelShort.Application/Services/AuthService.cs` (lines 207–257)**:
  - Line 213 fetches existing external user with `FirstOrDefaultAsync(...)` (default `isTracking: false`).
  - Only sets `AvatarUrl` in `if (user == null)` (line 229).
  - Calls `BuildAuthResponseAsync(user)` (line 246), which inserts a `RefreshToken` and returns `AvatarUrl = user.AvatarUrl ?? string.Empty`.
- **`ReelShort.Infrastructure/Repositories/Repository.cs` (lines 38–41, 53–57, 81–84)**: `FirstOrDefaultAsync` uses `AsNoTracking()` when `isTracking` is `false`. `UpdateAsync` calls `_dbSet.Update(entity)`.
- **`ReelShort.Infrastructure/Services/ExternalAuthValidator.cs` (lines 71–72, 135–140)**: Passes `payload.Picture` (Google) and `profile.Picture?.Data?.Url` (Facebook) untrimmed/unvalidated into `ValidatedExternalIdentity`.
- **Architecture & dependency rules**: `ReelShort.Domain` has no dependencies; business logic belongs in `ReelShort.Application` (`AuthService`), external provider parsing in `ReelShort.Infrastructure` (`ExternalAuthValidator`), reusable UI in `ReelShort.Web/src/components/common/`.
- **Worktree constraint**: There are pre-existing uncommitted changes in `AuthController.cs`, `TokenBlacklistMiddleware.cs`, `IAuthService.cs`, `AuthService.cs`, `Repository.cs`, `App.tsx`, `api.ts`, `Sidebar.tsx`, `types.ts`, `session.ts`, and untracked exception/DTO/plan files. All unrelated changes must be preserved intact.

---

## Selected Solution & Trade-offs

1. **Dedicated `Avatar` component (`ReelShort.Web/src/components/common/Avatar.tsx`) vs. inline `<img>` logic in `Sidebar` and `Profile`**:
   - *Selected*: Small, focused `Avatar.tsx` component rendering a single `<img>` with `referrerPolicy="no-referrer"`, trimmed `src`, and 2-tier state-driven fallback (`fallbackSrc` -> inline SVG data URI) keyed by URL values (`failedPrimarySrc`, `failedFallbackSrc`) rather than `useEffect`.
   - *Why*: Avoids duplicating error-state logic across `Sidebar.tsx` and `Profile.tsx`, keeps `Sidebar` and `Profile` clean, eliminates `useEffect` synchronization bugs when `src` changes, guarantees zero infinite `onError` loops, and preserves existing CSS selectors (`.mini-user img`, `.profile-avatar`) because it renders a plain `<img>`.
   - *Trade-off*: Adds one small (~45-line) file in `src/components/common/`, justified because avatar rendering with referrer/fallback handling is shared UI reused across multiple features.

2. **Backend avatar sync policy on existing external users**:
   - *Selected*: Update `user.AvatarUrl` whenever the external provider supplies a non-empty valid `http`/`https` URL that differs from `user.AvatarUrl`; never clear `user.AvatarUrl` when the provider returns `null`/empty.
   - *Why*: Fixes accounts created when `AvatarUrl` was missing or stale (especially expiring Facebook CDN URLs and updated Google profile photos) without risking avatar loss if a provider temporarily omits the picture claim.
   - *Trade-off / Future note*: Currently ReelShort has no custom user-uploaded avatar feature. If custom avatar uploads are added later, this sync should be revisited (e.g., only overwrite when `AvatarUrl` is empty or matches a provider-managed flag).

3. **Normalizing avatar URLs at both `ExternalAuthValidator` and `AuthService`**:
   - *Selected*: Extract a small `NormalizeAvatarUrl` helper in `ExternalAuthValidator.cs` (trim + verify `http`/`https` absolute URI) and apply the same defensive normalization in `AuthService.ExternalLoginAsync`.
   - *Why*: `ExternalAuthValidator` ensures clean provider data at the infrastructure boundary, while `AuthService` protects the domain invariant even when called directly with arbitrary `ValidatedExternalIdentity` inputs (e.g., in unit tests or future providers).

---

## Ordered Implementation Steps

1. **Normalize provider avatar URLs in `ReelShort.Infrastructure/Services/ExternalAuthValidator.cs`**:
   - Add a private static helper `NormalizeAvatarUrl(string? avatarUrl)` that returns `null` if `string.IsNullOrWhiteSpace(avatarUrl)`, trims it, and verifies `Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)`; return `trimmed` if valid, else `null`.
   - Pass `NormalizeAvatarUrl(payload.Picture)` in `ValidateGoogleAsync` (line 72) and `NormalizeAvatarUrl(profile.Picture?.Data?.Url)` in `ValidateFacebookAsync` (line 140).

2. **Sync `AvatarUrl` for existing external users in `ReelShort.Application/Services/AuthService.cs`**:
   - Add a private static helper `NormalizeExternalAvatarUrl(string? avatarUrl)` matching the same trim + `http`/`https` absolute URI validation.
   - In `ExternalLoginAsync(ValidatedExternalIdentity identity)`:
     - Compute `var incomingAvatarUrl = NormalizeExternalAvatarUrl(identity.AvatarUrl);`.
     - Fetch existing user with tracking enabled:
       ```csharp
       var user = await _userRepository.FirstOrDefaultAsync(
           u => u.ExternalProvider == identity.Provider && u.ExternalSubject == identity.Subject,
           isTracking: true);
       ```
     - In the `if (user == null)` branch, assign `AvatarUrl = incomingAvatarUrl`.
     - Add an `else` branch for existing users:
       ```csharp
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
       ```
     - Keep `return await BuildAuthResponseAsync(user);` unchanged (it reads the updated `user.AvatarUrl`).
     - Do not log any tokens or secrets; logging `Provider` and `UserId` only is safe.

3. **Create reusable `Avatar` component at `ReelShort.Web/src/components/common/Avatar.tsx`**:
   - Define `AvatarProps` (`src?: string | null; fallbackSrc: string; alt?: string; className?: string;`).
   - Define a compact `INLINE_FALLBACK_AVATAR` SVG data URI (neutral circle + user silhouette).
   - Track `[failedPrimarySrc, setFailedPrimarySrc]` and `[failedFallbackSrc, setFailedFallbackSrc]` (`useState<string | null>(null)`).
   - Compute:
     - `trimmedSrc = src?.trim() ?? ''`
     - `trimmedFallback = fallbackSrc.trim()`
     - `usePrimary = Boolean(trimmedSrc) && failedPrimarySrc !== trimmedSrc`
     - `useFallback = !usePrimary && Boolean(trimmedFallback) && failedFallbackSrc !== trimmedFallback && trimmedFallback !== failedPrimarySrc`
     - `resolvedSrc = usePrimary ? trimmedSrc : useFallback ? trimmedFallback : INLINE_FALLBACK_AVATAR`
   - Render `<img className={className} src={resolvedSrc} alt={alt} referrerPolicy="no-referrer" onError={handleError} />`, where `handleError` records `trimmedSrc` if `usePrimary`, or `trimmedFallback` if `useFallback`, and does nothing on the terminal inline fallback.

4. **Update `ReelShort.Web/src/components/layout/Sidebar.tsx`**:
   - Import `Avatar` from `../common/Avatar`.
   - Replace line 55 `<img src={user.avatarUrl || 'https://i.pravatar.cc/80?img=11'} alt="" />` with:
     `<Avatar src={user.avatarUrl} fallbackSrc="https://i.pravatar.cc/80?img=11" alt="" />`.

5. **Update `ReelShort.Web/src/features/profile/Profile.tsx`**:
   - Import `Avatar` from `../../components/common/Avatar` and `type { User }` from `../../types`.
   - Add explicit `interface ProfileProps { user: User | null; onLogin: () => void; }` and type the component signature `export default function Profile({ user, onLogin }: ProfileProps)`.
   - Replace line 9 `<img className="profile-avatar" src={current.avatarUrl} alt="" />` with:
     `<Avatar className="profile-avatar" src={user?.avatarUrl} fallbackSrc="https://i.pravatar.cc/180?img=47" alt="" />` (keeping `current.username` fallback `'thuytrang'` for guest view).

6. **Fix empty-string merge in `ReelShort.Web/src/features/auth/session.ts`**:
   - In `mergeUserProfileIntoSession(profile: CurrentUser)`:
     ```ts
     const profileAvatar = profile.avatarUrl?.trim();
     const latestAvatar = latest.id === profile.id ? latest.avatarUrl?.trim() : undefined;
     ```
     and set `avatarUrl: profileAvatar || latestAvatar || undefined`.

7. **Format frontend files and run validation**:
   - Ensure Prettier formatting matches `.prettierrc.json` (`npm --prefix ReelShort.Web run format:check`).

---

## Test Cases & Validation Commands

### Build, Typecheck & Format Commands
```bash
dotnet build ReelShort.slnx
npm --prefix ReelShort.Web run build
npx --prefix ReelShort.Web tsc --noEmit
npm --prefix ReelShort.Web run format:check
```

### Verification / Test Scenarios
Since the repository currently has no backend or frontend test project, verify both via targeted unit/script checks where practical and manual/live checks (or document any live Google OAuth checks that require credentials/running DB):

1. **Backend `AuthService.ExternalLoginAsync` behavior**:
   - **New external user with Google picture URL**: `user.AvatarUrl` is stored trimmed; `AuthResponse.AvatarUrl` returns it.
   - **Existing external user with `AvatarUrl = null` or `""` logging in with non-empty Google picture URL**: `user.AvatarUrl`, `UpdatedAt`, `UpdatedBy` are updated via tracked entity + `UpdateAsync` + `SaveChangesAsync`; `AuthResponse.AvatarUrl` and subsequent `GetCurrentUserAsync` return the new URL.
   - **Existing external user with outdated URL logging in with a different non-empty URL**: `user.AvatarUrl` updates to the new URL and persists.
   - **Existing external user logging in with the exact same URL**: `UpdateAsync` is NOT called; login succeeds cleanly.
   - **Existing external user with valid `AvatarUrl` logging in when provider returns `null` / `""` / `"   "`**: existing `user.AvatarUrl` is preserved (not overwritten).
   - **Invalid/non-HTTP(S) avatar URL** (e.g., `"javascript:alert(1)"` or `"   "`): normalized to `null`; not saved and does not overwrite an existing valid URL.
2. **Frontend `Avatar`, `Sidebar`, `Profile`, and `session.ts` behavior**:
   - **Rendered DOM attributes**: Both Sidebar and Profile avatar `<img>` elements include `referrerpolicy="no-referrer"`.
   - **Google avatar URL on `http://localhost:5173`**: Loads and displays in both Sidebar and Profile with no `Referer` header sent on the image request.
   - **Logged-in user with `avatarUrl: ""` or `"   "`**: Both Sidebar (`i.pravatar.cc/80?img=11`) and Profile (`i.pravatar.cc/180?img=47`) immediately render their fallback image without `<img src="" />`.
   - **Broken primary URL**: Firing `error` on primary `src` switches cleanly to `fallbackSrc`.
   - **Broken primary AND broken fallback URL**: Firing `error` again switches to inline SVG data URI and never loops.
   - **Dynamic `src` change after error**: Changing `src` to a new valid URL resets to attempting the new primary URL.
   - **`mergeUserProfileIntoSession`**:
     - `profile.avatarUrl = ""` + `latest.avatarUrl = "https://lh3.googleusercontent.com/a/123"` (same `id`) -> keeps `"https://lh3.googleusercontent.com/a/123"`.
     - `profile.avatarUrl = "https://lh3.googleusercontent.com/a/new"` -> updates to `"https://lh3.googleusercontent.com/a/new"`.
     - `profile.avatarUrl = ""` + different `latest.id` -> does not copy previous user's avatar (`undefined`).

---

## Risks, Assumptions & Rollback

- **Assumptions**:
  - ReelShort currently has no user-uploaded custom avatar feature, so syncing provider avatar URLs on external login does not overwrite user-chosen custom avatars.
  - Existing external placeholder URLs (`https://i.pravatar.cc/80?img=11` and `https://i.pravatar.cc/180?img=47`) should remain the primary fallback to preserve current visual design, backed by an inline SVG fallback if `i.pravatar.cc` is unreachable.
- **Risks & Mitigations**:
  - *Tracking conflict in EF Core*: Fetching `user` with `isTracking: true` and calling `UpdateAsync(user)` + `SaveChangesAsync()` before `BuildAuthResponseAsync(user)` follows the exact pattern already proven in `LogoutAsync` and `RefreshTokenAsync`, avoiding detached-entity bugs.
  - *Pre-existing dirty worktree*: Keep edits strictly limited to the 6 files listed above; do not revert or reformat unrelated modified files.
- **Rollback**: All changes are self-contained without DB migrations or API breaking changes; reverting the 6 touched files restores prior behavior cleanly.
