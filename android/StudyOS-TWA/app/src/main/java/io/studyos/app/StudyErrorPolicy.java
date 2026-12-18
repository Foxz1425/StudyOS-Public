// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

/**
 * Pure classification of loading failures so the native error screen can distinguish no network,
 * timeout, TLS certificate rejection and generic failures offline. WebView error-code integers are
 * public/stable platform constants, mirrored here so the policy stays JVM-testable.
 */
public final class StudyErrorPolicy {

    public static final int ERROR_UNKNOWN = -1;
    public static final int ERROR_HOST_LOOKUP = -2;
    public static final int ERROR_UNSUPPORTED_AUTH_SCHEME = -3;
    public static final int ERROR_AUTHENTICATION = -4;
    public static final int ERROR_PROXY_AUTHENTICATION = -5;
    public static final int ERROR_CONNECT = -6;
    public static final int ERROR_IO = -7;
    public static final int ERROR_TIMEOUT = -8;
    public static final int ERROR_FAILED_SSL_HANDSHAKE = -11;

    public enum Kind {
        NO_NETWORK, TIMEOUT, TLS, LOGIN_EXPIRED, LOGIN_REQUIRED, GENERIC
    }

    private StudyErrorPolicy() {}

    /**
     * @param errorCode WebViewClient error code (or one of the mirrored constants)
     * @param networkAvailable whether an active network with INTERNET capability exists
     */
    public static Kind classifyWebError(int errorCode, boolean networkAvailable) {
        if (errorCode == ERROR_FAILED_SSL_HANDSHAKE) return Kind.TLS;
        if (errorCode == ERROR_TIMEOUT) return Kind.TIMEOUT;
        if (!networkAvailable) return Kind.NO_NETWORK;
        return Kind.GENERIC;
    }

    /** HTTP status failures reported for the main frame; null when the status is not an error. */
    public static Kind classifyHttpStatus(int statusCode) {
        if (statusCode < 400) return null;
        if (statusCode == 408 || statusCode == 504) return Kind.TIMEOUT;
        return Kind.GENERIC;
    }
}
