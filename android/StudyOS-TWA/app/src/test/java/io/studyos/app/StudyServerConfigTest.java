// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

import org.junit.After;
import org.junit.Before;
import org.junit.Test;

/** Pure JVM tests for the runtime StudyOS server origin and strict HTTPS validation. */
public class StudyServerConfigTest {
    private static final String PLACEHOLDER = "https://study.example.invalid";

    @Before
    public void resetBefore() {
        StudyServerConfig.initialize(PLACEHOLDER, null);
    }

    @After
    public void resetAfter() {
        StudyServerConfig.initialize(PLACEHOLDER, null);
    }

    @Test
    public void normalizeAcceptsOnlyStrictHttpsOriginAndCanonicalisesIt() {
        assertEquals("https://study.example.test",
                StudyServerConfig.normalizeOrigin("  https://Study.Example.TEST/  "));
        assertEquals("https://study.example.test",
                StudyServerConfig.normalizeOrigin("HTTPS://STUDY.EXAMPLE.TEST:443///"));
        assertEquals("https://study.example.test:8443",
                StudyServerConfig.normalizeOrigin("https://study.example.test:8443/"));
        assertEquals("https://study.example.test:8443",
                StudyServerConfig.normalizeOrigin("https://study.example.test:8443"));
        assertEquals("https://localhost:9443",
                StudyServerConfig.normalizeOrigin("https://localhost:9443"));
        assertEquals("https://127.0.0.1:8443",
                StudyServerConfig.normalizeOrigin("https://127.0.0.1:8443"));
        assertTrue(StudyServerConfig.isValidOrigin("https://study.example.test"));
        assertEquals(PLACEHOLDER, StudyServerConfig.FALLBACK_ORIGIN);
        assertTrue(StudyServerConfig.isValidOrigin(StudyServerConfig.FALLBACK_ORIGIN));
    }

    @Test
    public void normalizeRejectsNonHttpsPathsUserInfoQueryFragmentAndMalformedOrigins() {
        String[] rejected = {
                null,
                "",
                "   ",
                "study.example.test",
                "//study.example.test",
                "http://study.example.test",
                "ftp://study.example.test",
                "https://user:pass@study.example.test",
                "https://user@study.example.test",
                "https://study.example.test/path",
                "https://study.example.test/path/",
                "https://study.example.test/%2F",
                "https://study.example.test/?x=1",
                "https://study.example.test?x=1",
                "https://study.example.test?",
                "https://study.example.test#frag",
                "https://study.example.test/#",
                "https://study.example.test:/",
                "https://study.example.test:0",
                "https://study.example.test:65536",
                "https://study.example.test:abc",
                "https://study..example.test",
                "https://-study.example.test",
                "https://study-.example.test",
                "https://study.example.test.",
                "https://study.example.test\\@evil.example.test",
                "https://study.example.test /",
                "https://study example.test",
                "https://[2001:db8::1]/"
        };
        for (String raw : rejected) {
            assertFalse("must reject: " + raw, StudyServerConfig.isValidOrigin(raw));
            try {
                StudyServerConfig.normalizeOrigin(raw);
                fail("must reject: " + raw);
            } catch (IllegalArgumentException expected) {
                // expected
            }
        }
    }

    @Test
    public void defaultAndSavedOriginAreResolvedSeparately() {
        StudyServerConfig.initialize("HTTPS://Default.Example.TEST/", null);
        assertEquals("https://default.example.test", StudyServerConfig.defaultOrigin());
        assertEquals("https://default.example.test", StudyServerConfig.currentOrigin());
        assertFalse(StudyServerConfig.isUserConfigured());

        StudyServerConfig.initialize("https://default.example.test",
                "https://Saved.Example.TEST:8443/");
        assertEquals("https://default.example.test", StudyServerConfig.defaultOrigin());
        assertEquals("https://saved.example.test:8443", StudyServerConfig.currentOrigin());
        assertTrue(StudyServerConfig.isUserConfigured());

        // Invalid persisted data must never activate; the build default is used until the user
        // completes the first-run screen again.
        StudyServerConfig.initialize("https://default.example.test", "http://not-https.example.test");
        assertEquals("https://default.example.test", StudyServerConfig.currentOrigin());
        assertFalse(StudyServerConfig.isUserConfigured());

        StudyServerConfig.initialize("not a server", null);
        assertEquals(PLACEHOLDER, StudyServerConfig.defaultOrigin());
        assertEquals(PLACEHOLDER, StudyServerConfig.currentOrigin());
        assertFalse(StudyServerConfig.isUserConfigured());
    }

    @Test
    public void runtimeSwitchUpdatesOriginRootAndPaths() {
        StudyServerConfig.initialize("https://build-default.example.test", null);
        StudyServerConfig.setOrigin("https://First.Example.TEST:8443/");
        assertEquals("https://first.example.test:8443", StudyServerConfig.currentOrigin());
        assertEquals("https://first.example.test:8443/", StudyServerConfig.rootUrl());
        assertEquals("https://first.example.test:8443/reminders",
                StudyServerConfig.url("/reminders"));
        assertTrue(StudyServerConfig.isUserConfigured());
        assertEquals("https://build-default.example.test", StudyServerConfig.defaultOrigin());

        StudyServerConfig.setOrigin("https://second.example.test:443");
        assertEquals("https://second.example.test", StudyServerConfig.currentOrigin());
        assertEquals("https://second.example.test/timetable",
                StudyServerConfig.url("/timetable"));
    }

    @Test
    public void urlRejectsRelativeAndSchemeRelativePaths() {
        for (String bad : new String[]{null, "", "reminders", "//evil.example.test", "https://evil.example.test"}) {
            try {
                StudyServerConfig.url(bad);
                fail("must reject path: " + bad);
            } catch (IllegalArgumentException expected) {
                // expected
            }
        }
        assertEquals("https://study.example.invalid/", StudyServerConfig.url("/"));
    }

    @Test
    public void trustRequiresExactConfiguredHttpsOriginIncludingCustomPort() {
        StudyServerConfig.initialize("https://study.example.test", null);
        assertTrue(StudyServerConfig.isTrustedOrigin("https", "study.example.test", -1, null));
        assertTrue(StudyServerConfig.isTrustedOrigin("HTTPS", "Study.Example.TEST", 443, null));
        assertTrue(StudyServerConfig.isTrustedUrl(
                "https://study.example.test/timetable?date=2026-12-18#lesson"));
        assertFalse(StudyServerConfig.isTrustedOrigin("http", "study.example.test", 443, null));
        assertFalse(StudyServerConfig.isTrustedOrigin("https", "other.example.test", 443, null));
        assertFalse(StudyServerConfig.isTrustedOrigin("https", "sub.study.example.test", 443, null));
        assertFalse(StudyServerConfig.isTrustedOrigin("https", "study.example.test", 8443, null));
        assertFalse(StudyServerConfig.isTrustedOrigin("https", "study.example.test", 443, "user"));
        assertFalse(StudyServerConfig.isTrustedUrl("http://study.example.test"));
        assertFalse(StudyServerConfig.isTrustedUrl("https://user@study.example.test/"));
        assertFalse(StudyServerConfig.isTrustedUrl("https://study.example.test:8443/"));
        assertFalse(StudyServerConfig.isTrustedUrl("https://study.example.test.evil.test/"));

        StudyServerConfig.setOrigin("https://custom.example.test:8443");
        assertTrue(StudyServerConfig.isTrustedOrigin("https", "custom.example.test", 8443, null));
        assertTrue(StudyServerConfig.isTrustedUrl("https://custom.example.test:8443/today"));
        assertFalse(StudyServerConfig.isTrustedOrigin("https", "custom.example.test", -1, null));
        assertFalse(StudyServerConfig.isTrustedOrigin("https", "custom.example.test", 443, null));
        assertFalse(StudyServerConfig.isTrustedOrigin("https", "study.example.test", 443, null));
    }

    @Test
    public void generatedBuildDefaultIsAValidOrigin() {
        assertTrue(StudyServerConfig.isValidOrigin(BuildConfig.DEFAULT_SERVER_ORIGIN));
    }
}
