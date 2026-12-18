// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * Tiny, strict JSON codec with zero dependencies.
 *
 * <p>The Android shell has no JSON library on its runtime classpath other than the framework
 * {@code org.json} (not available to plain JVM tests), and the D4 reminder store must be
 * verifiable without an Android device. This codec only produces what the reminder sync needs:
 * {@link LinkedHashMap} objects, {@link ArrayList} arrays, {@link String}, {@link Long},
 * {@link Double}, {@link Boolean} and {@code null}. Duplicate object keys, trailing content,
 * excessive nesting and non-finite numbers are rejected instead of silently accepted.
 */
public final class MiniJson {

    private static final int MAX_DEPTH = 24;

    private MiniJson() {
    }

    public static final class JsonException extends Exception {
        private static final long serialVersionUID = 1L;
        public final String code;

        JsonException(String code) {
            super(code);
            this.code = code;
        }
    }

    public static Object parse(String text) throws JsonException {
        if (text == null) throw new JsonException("json_null");
        Parser p = new Parser(text);
        p.skipWs();
        Object value = p.value(0);
        p.skipWs();
        if (p.pos != text.length()) throw new JsonException("json_trailing");
        return value;
    }

    @SuppressWarnings("unchecked")
    public static Map<String, Object> parseObject(String text) throws JsonException {
        Object value = parse(text);
        if (!(value instanceof Map)) throw new JsonException("json_not_object");
        return (Map<String, Object>) value;
    }

    public static String stringify(Object value) {
        StringBuilder sb = new StringBuilder(128);
        write(sb, value);
        return sb.toString();
    }

    private static void write(StringBuilder sb, Object value) {
        if (value == null) {
            sb.append("null");
        } else if (value instanceof String) {
            writeString(sb, (String) value);
        } else if (value instanceof Boolean) {
            sb.append(((Boolean) value).booleanValue() ? "true" : "false");
        } else if (value instanceof Integer || value instanceof Long || value instanceof Short || value instanceof Byte) {
            sb.append(((Number) value).longValue());
        } else if (value instanceof Double || value instanceof Float) {
            double d = ((Number) value).doubleValue();
            if (Double.isNaN(d) || Double.isInfinite(d)) throw new IllegalArgumentException("json_non_finite");
            sb.append(d);
        } else if (value instanceof Map) {
            sb.append('{');
            boolean first = true;
            for (Map.Entry<?, ?> e : ((Map<?, ?>) value).entrySet()) {
                if (!(e.getKey() instanceof String)) throw new IllegalArgumentException("json_key_not_string");
                if (!first) sb.append(',');
                first = false;
                writeString(sb, (String) e.getKey());
                sb.append(':');
                write(sb, e.getValue());
            }
            sb.append('}');
        } else if (value instanceof List) {
            sb.append('[');
            boolean first = true;
            for (Object item : (List<?>) value) {
                if (!first) sb.append(',');
                first = false;
                write(sb, item);
            }
            sb.append(']');
        } else {
            throw new IllegalArgumentException("json_unsupported_type");
        }
    }

    private static void writeString(StringBuilder sb, String s) {
        sb.append('"');
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            switch (c) {
                case '"': sb.append("\\\""); break;
                case '\\': sb.append("\\\\"); break;
                case '\n': sb.append("\\n"); break;
                case '\r': sb.append("\\r"); break;
                case '\t': sb.append("\\t"); break;
                case '\b': sb.append("\\b"); break;
                case '\f': sb.append("\\f"); break;
                default:
                    if (c < 0x20 || c == '\u2028' || c == '\u2029') {
                        sb.append("\\u");
                        String hex = Integer.toHexString(c);
                        for (int k = hex.length(); k < 4; k++) sb.append('0');
                        sb.append(hex);
                    } else {
                        sb.append(c);
                    }
            }
        }
        sb.append('"');
    }

    private static final class Parser {
        private final String s;
        private int pos;

        Parser(String s) {
            this.s = s;
        }

        void skipWs() {
            while (pos < s.length()) {
                char c = s.charAt(pos);
                if (c == ' ' || c == '\n' || c == '\r' || c == '\t') pos++;
                else break;
            }
        }

        Object value(int depth) throws JsonException {
            if (depth > MAX_DEPTH) throw new JsonException("json_depth");
            if (pos >= s.length()) throw new JsonException("json_eof");
            char c = s.charAt(pos);
            switch (c) {
                case '{': return object(depth);
                case '[': return array(depth);
                case '"': return string();
                case 't':
                    expect("true");
                    return Boolean.TRUE;
                case 'f':
                    expect("false");
                    return Boolean.FALSE;
                case 'n':
                    expect("null");
                    return null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return number();
                    throw new JsonException("json_unexpected_char");
            }
        }

        private void expect(String literal) throws JsonException {
            if (!s.regionMatches(pos, literal, 0, literal.length())) throw new JsonException("json_literal");
            pos += literal.length();
        }

        private Map<String, Object> object(int depth) throws JsonException {
            Map<String, Object> map = new LinkedHashMap<>();
            pos++; // {
            skipWs();
            if (pos < s.length() && s.charAt(pos) == '}') {
                pos++;
                return map;
            }
            while (true) {
                skipWs();
                if (pos >= s.length() || s.charAt(pos) != '"') throw new JsonException("json_object_key");
                String key = string();
                if (map.containsKey(key)) throw new JsonException("json_duplicate_key");
                skipWs();
                if (pos >= s.length() || s.charAt(pos) != ':') throw new JsonException("json_colon");
                pos++;
                skipWs();
                Object v = value(depth + 1);
                map.put(key, v);
                skipWs();
                if (pos >= s.length()) throw new JsonException("json_eof");
                char c = s.charAt(pos++);
                if (c == '}') return map;
                if (c != ',') throw new JsonException("json_object_sep");
            }
        }

        private List<Object> array(int depth) throws JsonException {
            List<Object> list = new ArrayList<>();
            pos++; // [
            skipWs();
            if (pos < s.length() && s.charAt(pos) == ']') {
                pos++;
                return list;
            }
            while (true) {
                skipWs();
                list.add(value(depth + 1));
                skipWs();
                if (pos >= s.length()) throw new JsonException("json_eof");
                char c = s.charAt(pos++);
                if (c == ']') return list;
                if (c != ',') throw new JsonException("json_array_sep");
            }
        }

        private String string() throws JsonException {
            pos++; // opening quote
            StringBuilder sb = new StringBuilder();
            while (true) {
                if (pos >= s.length()) throw new JsonException("json_string_eof");
                char c = s.charAt(pos++);
                if (c == '"') return sb.toString();
                if (c < 0x20) throw new JsonException("json_string_control");
                if (c != '\\') {
                    sb.append(c);
                    continue;
                }
                if (pos >= s.length()) throw new JsonException("json_escape_eof");
                char e = s.charAt(pos++);
                switch (e) {
                    case '"': sb.append('"'); break;
                    case '\\': sb.append('\\'); break;
                    case '/': sb.append('/'); break;
                    case 'b': sb.append('\b'); break;
                    case 'f': sb.append('\f'); break;
                    case 'n': sb.append('\n'); break;
                    case 'r': sb.append('\r'); break;
                    case 't': sb.append('\t'); break;
                    case 'u':
                        if (pos + 4 > s.length()) throw new JsonException("json_unicode_escape");
                        int code = 0;
                        for (int i = 0; i < 4; i++) {
                            int d = Character.digit(s.charAt(pos + i), 16);
                            if (d < 0) throw new JsonException("json_unicode_escape");
                            code = (code << 4) | d;
                        }
                        pos += 4;
                        sb.append((char) code);
                        break;
                    default:
                        throw new JsonException("json_escape");
                }
            }
        }

        private Object number() throws JsonException {
            int start = pos;
            if (s.charAt(pos) == '-') pos++;
            if (pos >= s.length()) throw new JsonException("json_number");
            if (s.charAt(pos) == '0') {
                pos++;
            } else if (s.charAt(pos) >= '1' && s.charAt(pos) <= '9') {
                while (pos < s.length() && s.charAt(pos) >= '0' && s.charAt(pos) <= '9') pos++;
            } else {
                throw new JsonException("json_number");
            }
            boolean floating = false;
            if (pos < s.length() && s.charAt(pos) == '.') {
                floating = true;
                pos++;
                if (pos >= s.length() || s.charAt(pos) < '0' || s.charAt(pos) > '9') throw new JsonException("json_number");
                while (pos < s.length() && s.charAt(pos) >= '0' && s.charAt(pos) <= '9') pos++;
            }
            if (pos < s.length() && (s.charAt(pos) == 'e' || s.charAt(pos) == 'E')) {
                floating = true;
                pos++;
                if (pos < s.length() && (s.charAt(pos) == '+' || s.charAt(pos) == '-')) pos++;
                if (pos >= s.length() || s.charAt(pos) < '0' || s.charAt(pos) > '9') throw new JsonException("json_number");
                while (pos < s.length() && s.charAt(pos) >= '0' && s.charAt(pos) <= '9') pos++;
            }
            String raw = s.substring(start, pos);
            try {
                if (!floating) return Long.parseLong(raw);
                double d = Double.parseDouble(raw);
                if (Double.isNaN(d) || Double.isInfinite(d)) throw new JsonException("json_number");
                return d;
            } catch (NumberFormatException e) {
                throw new JsonException("json_number");
            }
        }
    }
}
