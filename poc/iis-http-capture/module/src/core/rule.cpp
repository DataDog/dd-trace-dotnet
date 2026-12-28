#include "rule.h"
#include <cctype>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <map>

namespace capture
{
namespace
{
// ---- minimal JSON reader: one flat object; values are string, number, bool, null or array of strings

struct Value
{
    enum Kind { Null, Bool, Number, String, Array } kind = Null;
    bool b = false;
    double n = 0;
    std::string s;
    std::vector<std::string> a;
};

class Reader
{
public:
    explicit Reader(std::string_view t) : t_(t) {}

    bool ParseObject(std::map<std::string, Value>* out, std::string* err)
    {
        Ws();
        if (!Eat('{')) return Fail(err, "expected '{'");
        Ws();
        if (Eat('}')) return Finish(err);
        for (;;)
        {
            Ws();
            std::string key;
            if (!String(&key)) return Fail(err, "expected a string key");
            Ws();
            if (!Eat(':')) return Fail(err, "expected ':'");
            Ws();
            Value v;
            if (!ParseValue(&v)) return Fail(err, "invalid value for '" + key + "'");
            (*out)[key] = std::move(v);
            Ws();
            if (Eat(',')) continue;
            if (Eat('}')) break;
            return Fail(err, "expected ',' or '}'");
        }
        return Finish(err);
    }

private:
    std::string_view t_;
    size_t i_ = 0;

    bool Fail(std::string* err, const std::string& m)
    {
        if (err) *err = m + " at offset " + std::to_string(i_);
        return false;
    }
    bool Finish(std::string* err)
    {
        Ws();
        return i_ == t_.size() ? true : Fail(err, "trailing characters");
    }
    void Ws() { while (i_ < t_.size() && (t_[i_] == ' ' || t_[i_] == '\t' || t_[i_] == '\r' || t_[i_] == '\n')) i_++; }
    bool Eat(char c) { if (i_ < t_.size() && t_[i_] == c) { i_++; return true; } return false; }
    bool Lit(const char* w) { size_t n = std::char_traits<char>::length(w); if (t_.compare(i_, n, w) == 0) { i_ += n; return true; } return false; }

    bool String(std::string* out)
    {
        if (!Eat('"')) return false;
        out->clear();
        while (i_ < t_.size())
        {
            unsigned char c = static_cast<unsigned char>(t_[i_++]);
            if (c == '"') return true;
            if (c < 0x20) return false;
            if (c != '\\') { out->push_back(static_cast<char>(c)); continue; }
            if (i_ >= t_.size()) return false;
            char e = t_[i_++];
            switch (e)
            {
                case '"': case '\\': case '/': out->push_back(e); break;
                case 'b': out->push_back('\b'); break;
                case 'f': out->push_back('\f'); break;
                case 'n': out->push_back('\n'); break;
                case 'r': out->push_back('\r'); break;
                case 't': out->push_back('\t'); break;
                case 'u':
                {
                    if (i_ + 4 > t_.size()) return false;
                    unsigned cp = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        char h = t_[i_++];
                        cp <<= 4;
                        if (h >= '0' && h <= '9') cp |= h - '0';
                        else if (h >= 'a' && h <= 'f') cp |= h - 'a' + 10;
                        else if (h >= 'A' && h <= 'F') cp |= h - 'A' + 10;
                        else return false;
                    }
                    if (cp >= 0xD800 && cp <= 0xDFFF) return false; // surrogates are not needed in a rule
                    if (cp < 0x80) out->push_back(static_cast<char>(cp));
                    else if (cp < 0x800) { out->push_back(static_cast<char>(0xC0 | (cp >> 6))); out->push_back(static_cast<char>(0x80 | (cp & 0x3F))); }
                    else { out->push_back(static_cast<char>(0xE0 | (cp >> 12))); out->push_back(static_cast<char>(0x80 | ((cp >> 6) & 0x3F))); out->push_back(static_cast<char>(0x80 | (cp & 0x3F))); }
                    break;
                }
                default: return false;
            }
        }
        return false;
    }

    bool ParseValue(Value* v)
    {
        if (i_ >= t_.size()) return false;
        char c = t_[i_];
        if (c == '"') { v->kind = Value::String; return String(&v->s); }
        if (c == '[')
        {
            i_++;
            v->kind = Value::Array;
            Ws();
            if (Eat(']')) return true;
            for (;;)
            {
                Ws();
                std::string s;
                if (!String(&s)) return false;
                v->a.push_back(std::move(s));
                Ws();
                if (Eat(',')) continue;
                return Eat(']');
            }
        }
        if (Lit("true")) { v->kind = Value::Bool; v->b = true; return true; }
        if (Lit("false")) { v->kind = Value::Bool; v->b = false; return true; }
        if (Lit("null")) { v->kind = Value::Null; return true; }
        if (c == '-' || (c >= '0' && c <= '9'))
        {
            size_t s = i_;
            if (t_[i_] == '-') i_++;
            while (i_ < t_.size() && (std::isdigit(static_cast<unsigned char>(t_[i_])) || t_[i_] == '.' || t_[i_] == 'e' || t_[i_] == 'E' || t_[i_] == '+' || t_[i_] == '-')) i_++;
            std::string num(t_.substr(s, i_ - s));
            char* end = nullptr;
            v->n = std::strtod(num.c_str(), &end);
            if (end == nullptr || *end != 0 || !std::isfinite(v->n)) return false;
            v->kind = Value::Number;
            return true;
        }
        return false; // nested objects are not part of the rule format
    }
};

std::string Lower(std::string s)
{
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

bool IsInteger(double d) { return d == std::floor(d) && std::fabs(d) < 9e15; }

// days since 1970-01-01 for a civil date (proleptic Gregorian)
int64_t DaysFromCivil(int64_t y, unsigned m, unsigned d)
{
    y -= m <= 2;
    const int64_t era = (y >= 0 ? y : y - 399) / 400;
    const unsigned yoe = static_cast<unsigned>(y - era * 400);
    const unsigned doy = (153 * (m > 2 ? m - 3 : m + 9) + 2) / 5 + d - 1;
    const unsigned doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    return era * 146097 + static_cast<int64_t>(doe) - 719468;
}

void CivilFromDays(int64_t z, int64_t* y, unsigned* m, unsigned* d)
{
    z += 719468;
    const int64_t era = (z >= 0 ? z : z - 146096) / 146097;
    const unsigned doe = static_cast<unsigned>(z - era * 146097);
    const unsigned yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    *y = static_cast<int64_t>(yoe) + era * 400;
    const unsigned doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    const unsigned mp = (5 * doy + 2) / 153;
    *d = doy - (153 * mp + 2) / 5 + 1;
    *m = mp < 10 ? mp + 3 : mp - 9;
    *y += *m <= 2;
}
}

std::optional<int64_t> ParseIsoUtc(std::string_view t)
{
    // YYYY-MM-DDTHH:MM:SS[.fff]Z
    if (t.size() < 20 || t.back() != 'Z') return std::nullopt;
    auto num = [&](size_t pos, size_t len) -> int {
        int v = 0;
        for (size_t k = 0; k < len; k++)
        {
            if (pos + k >= t.size() || !std::isdigit(static_cast<unsigned char>(t[pos + k]))) return -1;
            v = v * 10 + (t[pos + k] - '0');
        }
        return v;
    };
    if (t[4] != '-' || t[7] != '-' || t[10] != 'T' || t[13] != ':' || t[16] != ':') return std::nullopt;
    int Y = num(0, 4), M = num(5, 2), D = num(8, 2), h = num(11, 2), mi = num(14, 2), s = num(17, 2);
    if (Y < 0 || M < 1 || M > 12 || D < 1 || D > 31 || h < 0 || h > 23 || mi < 0 || mi > 59 || s < 0 || s > 60) return std::nullopt;
    int ms = 0;
    size_t pos = 19;
    if (t[pos] == '.')
    {
        pos++;
        int digits = 0;
        while (pos < t.size() - 1 && std::isdigit(static_cast<unsigned char>(t[pos])))
        {
            if (digits < 3) { ms = ms * 10 + (t[pos] - '0'); digits++; }
            pos++;
        }
        if (digits == 0) return std::nullopt;
        while (digits++ < 3) ms *= 10;
    }
    if (pos != t.size() - 1) return std::nullopt;
    // reject impossible dates such as Feb 30
    int64_t days = DaysFromCivil(Y, static_cast<unsigned>(M), static_cast<unsigned>(D));
    int64_t y2; unsigned m2, d2;
    CivilFromDays(days, &y2, &m2, &d2);
    if (y2 != Y || static_cast<int>(m2) != M || static_cast<int>(d2) != D) return std::nullopt;
    return ((days * 24 + h) * 60 + mi) * 60 * 1000 + static_cast<int64_t>(s) * 1000 + ms;
}

std::string FormatIsoUtc(int64_t ms)
{
    int64_t secs = ms >= 0 ? ms / 1000 : -((-ms + 999) / 1000);
    int milli = static_cast<int>(ms - secs * 1000);
    int64_t days = secs >= 0 ? secs / 86400 : -((-secs + 86399) / 86400);
    int64_t rem = secs - days * 86400;
    int64_t y; unsigned m, d;
    CivilFromDays(days, &y, &m, &d);
    char buf[40];
    snprintf(buf, sizeof(buf), "%04lld-%02u-%02uT%02d:%02d:%02d.%03dZ", static_cast<long long>(y), m, d,
             static_cast<int>(rem / 3600), static_cast<int>(rem % 3600 / 60), static_cast<int>(rem % 60), milli);
    return buf;
}

std::optional<Rule> ParseRule(std::string_view json, std::string* error)
{
    std::map<std::string, Value> o;
    std::string err;
    Reader r(json);
    auto fail = [&](const std::string& m) -> std::optional<Rule> { if (error) *error = m; return std::nullopt; };
    if (!r.ParseObject(&o, &err)) return fail(err);

    Rule rule;
    auto it = o.find("rule_id");
    if (it == o.end() || it->second.kind != Value::String || it->second.s.empty()) return fail("rule_id must be a non-empty string");
    rule.rule_id = it->second.s;

    if ((it = o.find("enabled")) != o.end())
    {
        if (it->second.kind != Value::Bool) return fail("enabled must be a boolean");
        rule.enabled = it->second.b;
    }
    if ((it = o.find("expires_at")) != o.end() && it->second.kind != Value::Null)
    {
        if (it->second.kind != Value::String) return fail("expires_at must be a string");
        auto ms = ParseIsoUtc(it->second.s);
        if (!ms) return fail("expires_at must look like 2026-12-31T23:59:59Z");
        rule.expires_at_ms = *ms;
    }
    if ((it = o.find("path_prefix")) != o.end())
    {
        if (it->second.kind != Value::String || it->second.s.empty() || it->second.s[0] != '/') return fail("path_prefix must start with '/'");
        rule.path_prefix = it->second.s;
    }
    if ((it = o.find("status_min")) != o.end())
    {
        if (it->second.kind != Value::Number || !IsInteger(it->second.n) || it->second.n < 0 || it->second.n > 999) return fail("status_min must be an integer from 0 to 999");
        rule.status_min = static_cast<int>(it->second.n);
    }
    if ((it = o.find("max_body_bytes")) != o.end())
    {
        if (it->second.kind != Value::Number || !IsInteger(it->second.n) || it->second.n < 0) return fail("max_body_bytes must be a non-negative integer");
        rule.max_body_bytes = it->second.n > 65536 ? 65536 : static_cast<size_t>(it->second.n);
    }
    if ((it = o.find("max_records")) != o.end())
    {
        if (it->second.kind != Value::Number || !IsInteger(it->second.n) || it->second.n < 1) return fail("max_records must be a positive integer");
        rule.max_records = static_cast<size_t>(it->second.n);
    }
    if ((it = o.find("mask_headers")) != o.end())
    {
        if (it->second.kind != Value::Array) return fail("mask_headers must be an array of strings");
        rule.mask_headers.clear();
        for (auto& h : it->second.a) rule.mask_headers.push_back(Lower(h));
    }
    return rule;
}

bool RuleActive(const Rule& rule, int64_t now_ms)
{
    if (!rule.enabled) return false;
    if (rule.expires_at_ms && now_ms >= *rule.expires_at_ms) return false;
    return true;
}

bool ShouldCheckRuleFile(int64_t now_ms, int64_t last_check_ms) { return now_ms - last_check_ms >= 2000; }
bool ShouldReloadRule(int64_t file_mtime_ms, int64_t loaded_mtime_ms) { return file_mtime_ms != loaded_mtime_ms; }
}
