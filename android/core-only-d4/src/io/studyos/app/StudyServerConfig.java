// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import java.net.URI;
import java.net.URISyntaxException;
import java.util.Locale;
import java.util.regex.Pattern;

/**
 * Process-wide StudyOS server origin.
 *
 * <p>This is deliberately plain Java: the Android shell, the pure-JVM reminder services and the
 * D4 WebView bridge all derive their URLs and trust decisions from the same canonical origin.
 * The build supplies a default (or the clearly unusable {@link #FALLBACK_ORIGIN}), and
 * {@code StudyOSApplication} replaces it with the user's saved origin before any component runs.
 *
 * <p>Only an HTTPS origin is accepted: a hostname and an optional non-default port. Trailing
 * slashes, the scheme/host case and the default HTTPS port are normalised. Paths, user info,
 * query strings and fragments are rejected, and callers must never disable certificate or
 * hostname verification.
 */
public final class StudyServerConfig {
    private StudyServerConfig() {}

    /** Clearly unusable placeholder used when no build-time default was supplied. */
    public static final String FALLBACK_ORIGIN = "https://study.example.invalid";

    private static final int HTTPS_PORT = 443;
    private static final int MAX_ORIGIN_LENGTH = 2048;
    private static final Pattern HOST_LABEL = Pattern.compile(
            "[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?");
    private static final Object LOCK = new Object();

    private static volatile String defaultOrigin = FALLBACK_ORIGIN;
    private static volatile String currentOrigin = FALLBACK_ORIGIN;
    private static volatile boolean userConfigured;

    /**
     * Validates and canonicalises a user-entered HTTPS origin.
     *
     * @return {@code https://host[:port]} with a lower-case host, no trailing slash and no
     *         explicit default port.
     * @throws IllegalArgumentException for anything that is not a strict HTTPS origin.
     */
    public static String normalizeOrigin(String input) {
        if (input == null) throw new IllegalArgumentException("server origin is required");
        String value = input.trim();
        if (value.isEmpty() || value.length() > MAX_ORIGIN_LENGTH) {
            throw new IllegalArgumentException("server origin is empty or too long");
        }
        for (int i = 0; i < value.length(); i++) {
            char c = value.charAt(i);
            if (Character.isWhitespace(c) || Character.isISOControl(c) || c == '\\') {
                throw new IllegalArgumentException("server origin contains whitespace or control characters");
            }
        }

        URI uri;
        try {
            uri = new URI(value);
        } catch (URISyntaxException e) {
            throw new IllegalArgumentException("server origin is not a valid URI", e);
        }
        if (!uri.isAbsolute() || uri.isOpaque()) {
            throw new IllegalArgumentException("server origin must be absolute");
        }
        if (!"https".equalsIgnoreCase(uri.getScheme())) {
            throw new IllegalArgumentException("server origin must use HTTPS");
        }
        if (uri.getRawUserInfo() != null || uri.getUserInfo() != null) {
            throw new IllegalArgumentException("server origin must not contain user info");
        }
        if (uri.getRawQuery() != null || uri.getRawFragment() != null) {
            throw new IllegalArgumentException("server origin must not contain a query or fragment");
        }
        String rawAuthority = uri.getRawAuthority();
        if (rawAuthority == null || rawAuthority.isEmpty() || rawAuthority.indexOf('@') >= 0) {
            throw new IllegalArgumentException("server origin must contain an authority");
        }
        String host = uri.getHost();
        int port = uri.getPort();
        if (host == null) throw new IllegalArgumentException("server origin must contain a hostname");
        host = host.toLowerCase(Locale.ROOT);
        if (host.length() > 253 || !isValidHostname(host)) {
            throw new IllegalArgumentException("server origin contains an invalid hostname");
        }
        if (port != -1 && (port < 1 || port > 65535)) {
            throw new IllegalArgumentException("server origin contains an invalid port");
        }
        String lowerAuthority = rawAuthority.toLowerCase(Locale.ROOT);
        String expectedAuthority = host + (port == -1 ? "" : ":" + port);
        if (!lowerAuthority.equals(expectedAuthority)) {
            throw new IllegalArgumentException("server origin authority is not canonical");
        }

        // Accept only trailing slashes after the origin; any real path is rejected.
        String path = uri.getRawPath();
        if (path != null) {
            for (int i = 0; i < path.length(); i++) {
                if (path.charAt(i) != '/') {
                    throw new IllegalArgumentException("server origin must not contain a path");
                }
            }
        }
        int canonicalPort = port == HTTPS_PORT ? -1 : port;
        return "https://" + host + (canonicalPort == -1 ? "" : ":" + canonicalPort);
    }

    private static boolean isValidHostname(String host) {
        if (host.isEmpty() || host.charAt(0) == '.' || host.charAt(host.length() - 1) == '.') {
            return false;
        }
        String[] labels = host.split("\\.", -1);
        for (String label : labels) {
            if (!HOST_LABEL.matcher(label).matches()) return false;
        }
        return true;
    }

    public static boolean isValidOrigin(String input) {
        try {
            normalizeOrigin(input);
            return true;
        } catch (IllegalArgumentException e) {
            return false;
        }
    }

    /**
     * Initialises the process for an application start. An invalid build default falls back to
     * the unusable placeholder; an invalid/absent saved value leaves the app unconfigured so the
     * native first-run screen is shown again.
     */
    public static void initialize(String buildDefaultOrigin, String savedOrigin) {
        String nextDefault = canonicalOrNull(buildDefaultOrigin);
        if (nextDefault == null) nextDefault = FALLBACK_ORIGIN;
        String saved = canonicalOrNull(savedOrigin);
        synchronized (LOCK) {
            defaultOrigin = nextDefault;
            currentOrigin = saved == null ? nextDefault : saved;
            userConfigured = saved != null;
        }
    }

    private static String canonicalOrNull(String input) {
        try {
            return normalizeOrigin(input);
        } catch (IllegalArgumentException e) {
            return null;
        }
    }

    /** Activates a user-selected origin; callers persist it before invoking this. */
    public static void setOrigin(String origin) {
        String canonical = normalizeOrigin(origin);
        synchronized (LOCK) {
            currentOrigin = canonical;
            userConfigured = true;
        }
    }

    public static String currentOrigin() {
        return currentOrigin;
    }

    public static String defaultOrigin() {
        return defaultOrigin;
    }

    public static boolean isUserConfigured() {
        return userConfigured;
    }

    public static String rootUrl() {
        return currentOrigin + "/";
    }

    /** Joins the current origin with an absolute app path. Scheme-relative URLs are rejected. */
    public static String url(String path) {
        if (path == null || !path.startsWith("/") || path.startsWith("//")
                || path.indexOf('\\') >= 0 || path.indexOf('\r') >= 0 || path.indexOf('\n') >= 0) {
            throw new IllegalArgumentException("path must be an absolute app path");
        }
        return currentOrigin + path;
    }

    /**
     * Exact configured-origin trust check for a WebView source origin / intent URL. Subdomains
     * and other ports are not trusted.
     */
    public static boolean isTrustedOrigin(String scheme, String host, int port, String userInfo) {
        if (userInfo != null || host == null || scheme == null
                || !"https".equalsIgnoreCase(scheme)) {
            return false;
        }
        try {
            URI origin = new URI(currentOrigin);
            if (!host.equalsIgnoreCase(origin.getHost())) return false;
            int expectedPort = origin.getPort() == -1 ? HTTPS_PORT : origin.getPort();
            int actualPort = port == -1 ? HTTPS_PORT : port;
            return actualPort == expectedPort;
        } catch (URISyntaxException e) {
            return false;
        }
    }

    public static boolean isTrustedUrl(String rawUrl) {
        if (rawUrl == null) return false;
        try {
            URI uri = new URI(rawUrl);
            if (uri.getRawUserInfo() != null || uri.getUserInfo() != null) return false;
            return isTrustedOrigin(uri.getScheme(), uri.getHost(), uri.getPort(), null);
        } catch (URISyntaxException e) {
            return false;
        }
    }
}
