#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <shobjidl.h>
#include <thumbcache.h>
#include <shlwapi.h>
#include <propsys.h>
#include <propkey.h>
#include <oleidl.h>
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <string>
#include <vector>
#include <cstring>
#include <cwchar>
#include <cwctype>
#include <iterator>
#include <new>
#include <map>
#include <set>

namespace {
const CLSID ThumbnailId = { 0x71f39f36, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x06} };
const CLSID PreviewId   = { 0x71f39f37, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x07} };
std::atomic<long> g_objects{0};
std::atomic<long> g_locks{0};

struct ArchiveInfo {
    std::wstring format = L"Unknown archive";
    std::wstring extension = L"ARCHIVE";
    std::wstring size = L"Unknown";
    std::wstring entries = L"Not available for this format";
    std::wstring files = L"Not available";
    std::wstring folders = L"Not available";
    std::wstring encryption = L"Not determined";
    std::wstring multipart = L"Not determined";
    std::wstring compressed = L"Not available";
    std::wstring uncompressed = L"Not available";
    std::wstring ratio = L"Not available";
    std::wstring methods = L"Not determined";
    std::wstring comment = L"None";
    std::wstring entryPreview;
    std::wstring typeBreakdown;
    bool recognized = false;
};

std::wstring FormatBytes(ULONGLONG bytes) {
    const wchar_t* units[] = { L"bytes", L"KB", L"MB", L"GB", L"TB" };
    double value = static_cast<double>(bytes);
    int unit = 0;
    while (value >= 1024.0 && unit < 4) { value /= 1024.0; ++unit; }
    wchar_t text[64]{};
    if (unit == 0) swprintf_s(text, L"%llu bytes", bytes);
    else swprintf_s(text, L"%.2f %s", value, units[unit]);
    return text;
}

bool ReadAt(IStream* stream, ULONGLONG offset, void* buffer, ULONG bytes) {
    LARGE_INTEGER position{};
    position.QuadPart = static_cast<LONGLONG>(offset);
    if (FAILED(stream->Seek(position, STREAM_SEEK_SET, nullptr))) return false;
    ULONG read = 0;
    HRESULT hr = stream->Read(buffer, bytes, &read);
    return (hr == S_OK || hr == S_FALSE) && read == bytes;
}

std::wstring DecodeName(const BYTE* data, size_t size, bool utf8) {
    if (size == 0) return L"";
    UINT codePage = utf8 ? CP_UTF8 : CP_ACP;
    DWORD flags = utf8 ? MB_ERR_INVALID_CHARS : 0;
    int needed = MultiByteToWideChar(codePage, flags,
        reinterpret_cast<LPCCH>(data), static_cast<int>(size), nullptr, 0);
    if (needed <= 0 && utf8) {
        codePage = CP_ACP;
        flags = 0;
        needed = MultiByteToWideChar(codePage, flags, reinterpret_cast<LPCCH>(data),
            static_cast<int>(size), nullptr, 0);
    }
    if (needed <= 0) return L"[filename unavailable]";
    std::wstring value(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(codePage, flags, reinterpret_cast<LPCCH>(data),
        static_cast<int>(size), value.data(), needed);
    for (auto& ch : value) if (ch < 32 || ch == 127) ch = L' ';
    return value;
}

std::wstring CompressionName(unsigned method) {
    switch (method) {
    case 0: return L"Stored";
    case 8: return L"Deflate";
    case 9: return L"Deflate64";
    case 12: return L"BZip2";
    case 14: return L"LZMA";
    case 93: return L"Zstandard";
    case 95: return L"XZ";
    case 98: return L"PPMd";
    default: return L"Method " + std::to_wstring(method);
    }
}

std::wstring DetectFormat(const BYTE* data, size_t size) {
    if (size >= 4 && memcmp(data, "MSCF", 4) == 0) return L"CAB";
    if (size >= 6 && memcmp(data, "7z\xBC\xAF\x27\x1C", 6) == 0) return L"7-Zip";
    if (size >= 7 && memcmp(data, "Rar!\x1A\x07", 6) == 0) return L"RAR";
    if (size >= 14 && memcmp(data + 7, "**ACE**", 7) == 0) return L"ACE";   // after crc16, header size, type and flags
    if (size >= 4 && data[0] == 'P' && data[1] == 'K' &&
        ((data[2] == 3 && data[3] == 4) || (data[2] == 5 && data[3] == 6) || (data[2] == 7 && data[3] == 8))) return L"ZIP";
    if (size >= 2 && data[0] == 0x1F && data[1] == 0x8B) return L"GZIP";
    if (size >= 3 && memcmp(data, "BZh", 3) == 0) return L"BZIP2";
    if (size >= 6 && memcmp(data, "\xFD" "7zXZ", 5) == 0) return L"XZ";
    if (size >= 262 && memcmp(data + 257, "ustar", 5) == 0) return L"TAR";
    return L"";
}

bool EndsWithInsensitive(const std::wstring& value, const std::wstring& suffix) {
    if (value.size() < suffix.size()) return false;
    return _wcsicmp(value.c_str() + value.size() - suffix.size(), suffix.c_str()) == 0;
}

ArchiveInfo Inspect(IStream* stream, const std::wstring& path) {
    ArchiveInfo info;
    STATSTG stat{};
    std::wstring effectivePath = path;
    if (SUCCEEDED(stream->Stat(&stat, STATFLAG_DEFAULT))) {
        info.size = FormatBytes(stat.cbSize.QuadPart);
        if (effectivePath.empty() && stat.pwcsName) effectivePath = stat.pwcsName;
        if (stat.pwcsName) CoTaskMemFree(stat.pwcsName);
    }
    BYTE header[512]{};
    ULONG headerBytes = static_cast<ULONG>(std::min<ULONGLONG>(sizeof(header), stat.cbSize.QuadPart));
    if (headerBytes < 6 || !ReadAt(stream, 0, header, headerBytes)) return info;

    info.format = DetectFormat(header, headerBytes);
    if (info.format.empty()) {
        BYTE descriptor[5]{};
        if (ReadAt(stream, 32769, descriptor, sizeof(descriptor)) && memcmp(descriptor, "CD001", 5) == 0) {
            info.format = L"ISO";
        } else {
            for (ULONGLONG offset = 32769 + 2048; offset <= 32769 + 2048 * 31; offset += 2048) {
                if (ReadAt(stream, offset, descriptor, sizeof(descriptor)) &&
                    (memcmp(descriptor, "NSR02", 5) == 0 || memcmp(descriptor, "NSR03", 5) == 0)) {
                    info.format = L"UDF";
                    break;
                }
            }
        }
    }
    info.recognized = !info.format.empty();
    if (!info.recognized) return info;

    if (info.format == L"ZIP" && stat.cbSize.QuadPart >= 22) {
        const ULONGLONG tailLength = std::min<ULONGLONG>(stat.cbSize.QuadPart, 65557);
        std::vector<BYTE> tail(static_cast<size_t>(tailLength));
        if (ReadAt(stream, stat.cbSize.QuadPart - tailLength, tail.data(), static_cast<ULONG>(tail.size()))) {
            const BYTE signature[] = { 0x50, 0x4B, 0x05, 0x06 };
            auto found = std::find_end(tail.begin(), tail.end(), std::begin(signature), std::end(signature));
            if (found != tail.end() && static_cast<size_t>(tail.end() - found) >= 22) {
                const size_t eocd = static_cast<size_t>(found - tail.begin());
                auto u16 = [&](size_t at) -> unsigned { return tail[at] | (static_cast<unsigned>(tail[at + 1]) << 8); };
                const unsigned disk = u16(eocd + 4);
                const unsigned centralDisk = u16(eocd + 6);
                const unsigned entriesOnDisk = u16(eocd + 8);
                const unsigned entries = u16(eocd + 10);
                const unsigned centralSize = tail[eocd + 12] | (static_cast<unsigned>(tail[eocd + 13]) << 8) |
                    (static_cast<unsigned>(tail[eocd + 14]) << 16) | (static_cast<unsigned>(tail[eocd + 15]) << 24);
                const unsigned centralOffset = tail[eocd + 16] | (static_cast<unsigned>(tail[eocd + 17]) << 8) |
                    (static_cast<unsigned>(tail[eocd + 18]) << 16) | (static_cast<unsigned>(tail[eocd + 19]) << 24);
                info.multipart = (disk != 0 || centralDisk != 0 || entriesOnDisk != entries) ? L"Yes" : L"No";
                if (entries == 0xFFFF || centralSize == 0xFFFFFFFF || centralOffset == 0xFFFFFFFF) {
                    info.entries = L"65,535+ (ZIP64)";
                } else {
                    info.entries = std::to_wstring(entries);
                    if (centralSize <= 8 * 1024 * 1024 && centralOffset <= stat.cbSize.QuadPart &&
                        centralSize <= stat.cbSize.QuadPart - centralOffset) {
                        std::vector<BYTE> directory(centralSize);
                        if (centralSize == 0 || ReadAt(stream, centralOffset, directory.data(), centralSize)) {
                            size_t cursor = 0;
                            unsigned files = 0, folders = 0, encrypted = 0, parsed = 0;
                            ULONGLONG compressedTotal = 0, uncompressedTotal = 0;
                            bool zip64SizesPresent = false;
                            std::set<unsigned> compressionMethods;
                            std::map<std::wstring, unsigned> extensions;
                            std::wstring listing;
                            while (cursor + 46 <= directory.size() && parsed < 100000) {
                                const BYTE* entry = directory.data() + cursor;
                                if (entry[0] != 0x50 || entry[1] != 0x4B || entry[2] != 0x01 || entry[3] != 0x02) break;
                                auto field = [&](size_t at) -> unsigned { return entry[at] | (static_cast<unsigned>(entry[at + 1]) << 8); };
                                auto field32 = [&](size_t at) -> ULONGLONG {
                                    return static_cast<ULONGLONG>(entry[at]) |
                                        (static_cast<ULONGLONG>(entry[at + 1]) << 8) |
                                        (static_cast<ULONGLONG>(entry[at + 2]) << 16) |
                                        (static_cast<ULONGLONG>(entry[at + 3]) << 24);
                                };
                                unsigned flags = field(8), method = field(10);
                                unsigned nameLength = field(28), extraLength = field(30), commentLength = field(32);
                                if (cursor + 46ULL + nameLength + extraLength + commentLength > directory.size()) break;
                                const BYTE* nameBytes = entry + 46;
                                std::wstring name = DecodeName(nameBytes, nameLength, (flags & (1u << 11)) != 0);
                                bool isFolder = nameLength > 0 && (nameBytes[nameLength - 1] == '/' || nameBytes[nameLength - 1] == '\\');
                                if (flags & 1) ++encrypted;
                                if (isFolder) ++folders; else {
                                    ++files;
                                    size_t slash = name.find_last_of(L"/\\");
                                    size_t dot = name.find_last_of(L'.');
                                    std::wstring extension = (dot != std::wstring::npos &&
                                        (slash == std::wstring::npos || dot > slash))
                                        ? name.substr(dot) : L"[no extension]";
                                    if (extension.size() > 16) extension = L"[other]";
                                    ++extensions[extension];
                                }
                                const ULONGLONG compressedSize = field32(20);
                                const ULONGLONG uncompressedSize = field32(24);
                                if (compressedSize == 0xFFFFFFFFULL || uncompressedSize == 0xFFFFFFFFULL)
                                    zip64SizesPresent = true;
                                else {
                                    compressedTotal += compressedSize;
                                    uncompressedTotal += uncompressedSize;
                                }
                                compressionMethods.insert(method);
                                if (parsed < 40) {
                                    listing += (isFolder ? L"[Folder] " : L"[File]   ") + name + L"\r\n";
                                }
                                cursor += 46 + nameLength + extraLength + commentLength;
                                ++parsed;
                            }
                            if (parsed == entries) {
                                info.files = std::to_wstring(files);
                                info.folders = std::to_wstring(folders);
                                info.encryption = encrypted ? L"Yes (one or more entries)" : L"No encrypted entries detected";
                                if (zip64SizesPresent) {
                                    info.compressed = L"Unavailable (ZIP64 entry sizes)";
                                    info.uncompressed = L"Unavailable (ZIP64 entry sizes)";
                                    info.ratio = L"Unavailable (ZIP64 entry sizes)";
                                } else {
                                    info.compressed = FormatBytes(compressedTotal);
                                    info.uncompressed = FormatBytes(uncompressedTotal);
                                    if (uncompressedTotal == 0) info.ratio = L"Not meaningful (no uncompressed data)";
                                    else if (compressedTotal == 0) info.ratio = L"Unavailable (zero compressed-size metadata)";
                                    else {
                                        wchar_t ratioText[64]{};
                                        swprintf_s(ratioText, L"%.1f:1", static_cast<double>(uncompressedTotal) /
                                            static_cast<double>(compressedTotal));
                                        info.ratio = ratioText;
                                    }
                                }
                                std::wstring methodList;
                                for (unsigned method : compressionMethods) {
                                    if (!methodList.empty()) methodList += L", ";
                                    methodList += CompressionName(method);
                                }
                                info.methods = methodList.empty() ? L"None" : methodList;
                                info.entryPreview = listing;
                                for (const auto& item : extensions) {
                                    if (!info.typeBreakdown.empty()) info.typeBreakdown += L", ";
                                    info.typeBreakdown += item.first + L": " + std::to_wstring(item.second);
                                }
                                if (info.typeBreakdown.empty()) info.typeBreakdown = L"No files";
                            } else {
                                info.encryption = L"Not determined (central directory is incomplete)";
                            }
                        }
                    }
                }
                if (info.encryption == L"Not determined") info.encryption = L"Not determined (ZIP directory unavailable)";
                const unsigned archiveCommentLength = u16(eocd + 20);
                if (archiveCommentLength > 0 && eocd + 22ULL + archiveCommentLength <= tail.size()) {
                    info.comment = DecodeName(tail.data() + eocd + 22, archiveCommentLength, true);
                    if (info.comment.size() > 512) info.comment = info.comment.substr(0, 512) + L"...";
                }
            }
        }
    }

    if (!effectivePath.empty()) {
        std::wstring lower = effectivePath;
        std::transform(lower.begin(), lower.end(), lower.begin(), [](wchar_t ch) { return static_cast<wchar_t>(towlower(ch)); });
        bool volume = EndsWithInsensitive(lower, L".7z.001") ||
            (lower.find(L".part") != std::wstring::npos && lower.find(L".rar") != std::wstring::npos) ||
            EndsWithInsensitive(lower, L".r00") || EndsWithInsensitive(lower, L".z01");
        if (volume) info.multipart = L"Yes (volume filename)";
        else if (info.multipart == L"Not determined") info.multipart = L"No volume suffix detected";
        size_t dot = lower.find_last_of(L'.');
        if (dot != std::wstring::npos) info.extension = lower.substr(dot + 1);
    }
    if (info.multipart == L"Not determined") info.multipart = L"Not determined for this format";
    if (info.format != L"ZIP" && info.encryption == L"Not determined")
        info.encryption = L"Not determined for this format";
    return info;
}

IStream* OpenPath(const wchar_t* path) {
    IStream* stream = nullptr;
    if (FAILED(SHCreateStreamOnFileEx(path, STGM_READ | STGM_SHARE_DENY_NONE, FILE_ATTRIBUTE_NORMAL, FALSE, nullptr, &stream)))
        return nullptr;
    return stream;
}

class InitStream {
protected:
    IStream* stream_ = nullptr;
    std::wstring path_;
    ArchiveInfo info_;
    ~InitStream() { if (stream_) stream_->Release(); }
    HRESULT SetStream(IStream* stream, const std::wstring& path) {
        if (!stream) return E_POINTER;
        ClearStream();
        stream_ = stream;
        stream_->AddRef();
        path_ = path;
        info_ = ArchiveInfo{};
        return S_OK;
    }
    void ClearStream() {
        if (stream_) { stream_->Release(); stream_ = nullptr; }
        path_.clear();
        info_ = ArchiveInfo{};
    }
    HRESULT LoadInfo() {
        if (!stream_) return E_UNEXPECTED;
        try { info_ = Inspect(stream_, path_); return S_OK; }
        catch (const std::bad_alloc&) { return E_OUTOFMEMORY; }
        catch (...) { return E_FAIL; }
    }
};

class ThumbnailHandler final : public IThumbnailProvider, public IInitializeWithStream, public IInitializeWithFile, private InitStream {
public:
    ThumbnailHandler() { ++g_objects; }
    ~ThumbnailHandler() { --g_objects; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER; *out = nullptr;
        if (iid == IID_IUnknown || iid == IID_IThumbnailProvider) *out = static_cast<IThumbnailProvider*>(this);
        else if (iid == IID_IInitializeWithStream) *out = static_cast<IInitializeWithStream*>(this);
        else if (iid == IID_IInitializeWithFile) *out = static_cast<IInitializeWithFile*>(this);
        else return E_NOINTERFACE;
        AddRef(); return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override { ULONG n = --refs_; if (!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE Initialize(IStream* stream, DWORD) override { return SetStream(stream, L""); }
    HRESULT STDMETHODCALLTYPE Initialize(LPCWSTR path, DWORD) override {
        if (!path) return E_POINTER;
        IStream* stream = OpenPath(path);
        if (!stream) return HRESULT_FROM_WIN32(ERROR_OPEN_FAILED);
        HRESULT hr = SetStream(stream, path); stream->Release(); return hr;
    }
    HRESULT STDMETHODCALLTYPE GetThumbnail(UINT cx, HBITMAP* bitmap, WTS_ALPHATYPE* alpha) override {
        if (!bitmap || !alpha) return E_POINTER;
        *bitmap = nullptr;
        if (!stream_) return E_UNEXPECTED;
        HRESULT inspect = LoadInfo();
        if (FAILED(inspect)) return inspect;
        UINT side = std::clamp<UINT>(cx, 48, 1024);
        BITMAPINFO info{}; info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth = side; info.bmiHeader.biHeight = -static_cast<LONG>(side);
        info.bmiHeader.biPlanes = 1; info.bmiHeader.biBitCount = 32; info.bmiHeader.biCompression = BI_RGB;
        void* pixels = nullptr;
        HDC screen = GetDC(nullptr);
        HBITMAP image = CreateDIBSection(screen, &info, DIB_RGB_COLORS, &pixels, nullptr, 0);
        if (screen) ReleaseDC(nullptr, screen);
        if (!image || !pixels) { if (image) DeleteObject(image); return E_OUTOFMEMORY; }

        DWORD background = RGB(28, 38, 54);
        if (info_.format == L"ZIP") background = RGB(35, 86, 145);
        else if (info_.format == L"7-Zip") background = RGB(42, 112, 91);
        else if (info_.format == L"RAR") background = RGB(137, 76, 48);
        else if (info_.format == L"ACE") background = RGB(126, 86, 48);
        else if (info_.format == L"CAB") background = RGB(49, 104, 73);
        else if (info_.format == L"TAR" || info_.format == L"GZIP" || info_.format == L"BZIP2" || info_.format == L"XZ") background = RGB(104, 76, 143);
        DWORD dibColor = (GetRValue(background) << 16) | (GetGValue(background) << 8) | GetBValue(background);
        std::fill_n(static_cast<DWORD*>(pixels), static_cast<size_t>(side) * side, dibColor);
        HDC dc = CreateCompatibleDC(nullptr);
        if (!dc) { DeleteObject(image); return E_OUTOFMEMORY; }
        HGDIOBJ old = SelectObject(dc, image);
        RECT rect{ 0, 0, static_cast<LONG>(side), static_cast<LONG>(side) };
        HBRUSH accent = CreateSolidBrush(RGB(240, 190, 76));
        RECT strip{ 0, 0, static_cast<LONG>(side), static_cast<LONG>(std::max<UINT>(5, side / 24)) };
        FillRect(dc, &strip, accent); DeleteObject(accent);
        SetBkMode(dc, TRANSPARENT);
        SetTextColor(dc, RGB(255, 255, 255));
        HFONT font = CreateFontW(static_cast<int>(side / 5), 0, 0, 0, FW_BOLD, FALSE, FALSE, FALSE,
            DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe UI");
        HGDIOBJ oldFont = SelectObject(dc, font);
        std::wstring label = info_.recognized ? info_.format : L"ARCA";
        if (label == L"7-Zip") label = L"7Z";
        if (label == L"GZIP") label = L"GZ";
        if (label == L"BZIP2") label = L"BZ2";
        if (label == L"Unknown archive") label = L"ARC";
        RECT labelRect{ 0, static_cast<LONG>(side * 0.24), static_cast<LONG>(side), static_cast<LONG>(side * 0.72) };
        DrawTextW(dc, label.c_str(), -1, &labelRect, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
        SelectObject(dc, oldFont);
        DeleteObject(font);
        std::wstring countLabel = info_.entries == L"Not available for this format"
            ? L"ARCHIVE" : info_.entries + L" ITEMS";
        HFONT smallFont = CreateFontW(static_cast<int>(std::max<UINT>(10, side / 14)), 0, 0, 0, FW_SEMIBOLD,
            FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
            CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe UI");
        HGDIOBJ oldSmallFont = SelectObject(dc, smallFont);
        RECT countRect{ 0, static_cast<LONG>(side * 0.67), static_cast<LONG>(side), static_cast<LONG>(side * 0.9) };
        DrawTextW(dc, countLabel.c_str(), -1, &countRect, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
        SelectObject(dc, oldSmallFont);
        DeleteObject(smallFont);
        SelectObject(dc, old);
        DeleteDC(dc);
        *bitmap = image; *alpha = WTSAT_RGB;
        return S_OK;
    }
private:
    std::atomic<ULONG> refs_{1};
};

class PreviewHandler final : public IPreviewHandler, public IInitializeWithStream, public IInitializeWithFile, public IObjectWithSite, public IOleWindow, private InitStream {
public:
    PreviewHandler() { ++g_objects; }
    ~PreviewHandler() { Unload(); --g_objects; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER; *out = nullptr;
        if (iid == IID_IUnknown || iid == IID_IPreviewHandler) *out = static_cast<IPreviewHandler*>(this);
        else if (iid == IID_IInitializeWithStream) *out = static_cast<IInitializeWithStream*>(this);
        else if (iid == IID_IInitializeWithFile) *out = static_cast<IInitializeWithFile*>(this);
        else if (iid == IID_IObjectWithSite) *out = static_cast<IObjectWithSite*>(this);
        else if (iid == IID_IOleWindow) *out = static_cast<IOleWindow*>(this);
        else return E_NOINTERFACE;
        AddRef(); return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override { ULONG n = --refs_; if (!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE Initialize(IStream* stream, DWORD) override { return SetStream(stream, L""); }
    HRESULT STDMETHODCALLTYPE Initialize(LPCWSTR path, DWORD) override {
        if (!path) return E_POINTER;
        IStream* stream = OpenPath(path);
        if (!stream) return HRESULT_FROM_WIN32(ERROR_OPEN_FAILED);
        HRESULT hr = SetStream(stream, path); stream->Release(); return hr;
    }
    HRESULT STDMETHODCALLTYPE SetSite(IUnknown* site) override {
        if (site_) { site_->Release(); site_ = nullptr; }
        if (frame_) { frame_->Release(); frame_ = nullptr; }
        site_ = site;
        if (site_) {
            site_->AddRef();
            site_->QueryInterface(IID_PPV_ARGS(&frame_));
        }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetSite(REFIID iid, void** site) override {
        if (!site) return E_POINTER;
        *site = nullptr;
        return site_ ? site_->QueryInterface(iid, site) : E_FAIL;
    }
    HRESULT STDMETHODCALLTYPE ContextSensitiveHelp(BOOL) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetWindow(HWND* window) override {
        if (!window) return E_POINTER;
        *window = child_;
        return child_ ? S_OK : E_FAIL;
    }
    HRESULT STDMETHODCALLTYPE SetWindow(HWND parent, const RECT* rect) override {
        if (!parent || !rect) return E_INVALIDARG;
        if (child_ && GetParent(child_) != parent) SetParent(child_, parent);
        parent_ = parent; rect_ = *rect;
        if (child_) MoveWindow(child_, rect_.left, rect_.top, rect_.right - rect_.left, rect_.bottom - rect_.top, TRUE);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetRect(const RECT* rect) override {
        if (!rect) return E_POINTER;
        rect_ = *rect;
        if (child_) MoveWindow(child_, rect_.left, rect_.top, rect_.right - rect_.left, rect_.bottom - rect_.top, TRUE);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE DoPreview() override {
        if (!parent_ || !stream_) return E_UNEXPECTED;
        HRESULT inspect = LoadInfo();
        if (FAILED(inspect)) return inspect;
        if (child_) { DestroyWindow(child_); child_ = nullptr; }
        std::wstring text;
        if (!info_.recognized) {
            text = L"Arca cannot identify this archive header.\r\n\r\nThe file may be damaged, incomplete, or an unsupported format.\r\n\r\nOriginal file has not been modified.";
        } else {
            text = L"ARCA ARCHIVE PREVIEW\r\n\r\nFormat: " + info_.format +
                L"\r\nArchive size: " + info_.size +
                L"\r\nEntries: " + info_.entries +
                L"\r\nFiles: " + info_.files +
                L"\r\nFolders: " + info_.folders +
                L"\r\nCompressed data: " + info_.compressed +
                L"\r\nUncompressed data: " + info_.uncompressed +
                L"\r\nExpansion ratio: " + info_.ratio +
                L"\r\nCompression methods: " + info_.methods +
                L"\r\nEncrypted entries: " + info_.encryption +
                L"\r\nMultipart: " + info_.multipart +
                L"\r\nFile types: " + info_.typeBreakdown +
                L"\r\nArchive comment: " + info_.comment +
                L"\r\n\r\nContents preview (first 40 entries; ZIP only):\r\n" +
                (info_.entryPreview.empty() ? L"Not available for this format or directory." : info_.entryPreview) +
                L"\r\nIntegrity: Not tested in Explorer\r\n\r\nOpen in Arca to browse all contents, test integrity, or extract safely.";
        }
        child_ = CreateWindowExW(WS_EX_CLIENTEDGE, L"EDIT", text.c_str(),
            WS_CHILD | WS_VISIBLE | WS_VSCROLL | ES_MULTILINE | ES_READONLY | ES_AUTOVSCROLL,
            rect_.left, rect_.top, rect_.right - rect_.left, rect_.bottom - rect_.top,
            parent_, nullptr, GetModuleHandleW(nullptr), nullptr);
        if (!child_) return HRESULT_FROM_WIN32(GetLastError());
        SendMessageW(child_, WM_SETFONT, reinterpret_cast<WPARAM>(GetStockObject(DEFAULT_GUI_FONT)), TRUE);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Unload() override {
        if (child_) { DestroyWindow(child_); child_ = nullptr; }
        parent_ = nullptr;
        ClearStream();
        if (frame_) { frame_->Release(); frame_ = nullptr; }
        if (site_) { site_->Release(); site_ = nullptr; }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetFocus() override { if (child_) ::SetFocus(child_); return S_OK; }
    HRESULT STDMETHODCALLTYPE QueryFocus(HWND* focus) override {
        if (!focus) return E_POINTER; *focus = GetFocus(); return S_OK;
    }
    HRESULT STDMETHODCALLTYPE TranslateAccelerator(MSG* message) override {
        return frame_ && message ? frame_->TranslateAccelerator(message) : S_FALSE;
    }
private:
    std::atomic<ULONG> refs_{1};
    IUnknown* site_{};
    IPreviewHandlerFrame* frame_{};
    HWND parent_{};
    HWND child_{};
    RECT rect_{};
};


class PropertyHandler final : public IPropertyStore, public IPropertyStoreCapabilities, public IInitializeWithStream, public IInitializeWithFile, private InitStream {
public:
    PropertyHandler() { ++g_objects; }
    ~PropertyHandler() { --g_objects; }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid == IID_IUnknown || iid == IID_IPropertyStore) *out = static_cast<IPropertyStore*>(this);
        else if (iid == IID_IInitializeWithStream) *out = static_cast<IInitializeWithStream*>(this);
        else if (iid == IID_IInitializeWithFile) *out = static_cast<IInitializeWithFile*>(this);
        else return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG remaining = --refs_;
        if (!remaining) delete this;
        return remaining;
    }
    HRESULT STDMETHODCALLTYPE Initialize(IStream* stream, DWORD) override {
        HRESULT hr = SetStream(stream, L"");
        if (SUCCEEDED(hr)) loadResult_ = E_PENDING;
        return hr;
    }
    HRESULT STDMETHODCALLTYPE Initialize(LPCWSTR path, DWORD) override {
        if (!path) return E_POINTER;
        IStream* stream = OpenPath(path);
        if (!stream) return HRESULT_FROM_WIN32(ERROR_OPEN_FAILED);
        HRESULT hr = SetStream(stream, path);
        stream->Release();
        if (SUCCEEDED(hr)) loadResult_ = E_PENDING;
        return hr;
    }

    HRESULT STDMETHODCALLTYPE GetCount(DWORD* count) override {
        if (!count) return E_POINTER;
        *count = static_cast<DWORD>(_countof(keys_));
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetAt(DWORD index, PROPERTYKEY* key) override {
        if (!key) return E_POINTER;
        if (index >= _countof(keys_)) return E_INVALIDARG;
        *key = keys_[index];
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetValue(REFPROPERTYKEY key, PROPVARIANT* value) override {
        if (!value) return E_POINTER;
        PropVariantInit(value);
        if (loadResult_ == E_PENDING) loadResult_ = LoadInfo();
        if (FAILED(loadResult_)) return loadResult_;

        std::wstring text;
        if (IsEqualPropertyKey(key, PKEY_Title) || IsEqualPropertyKey(key, PKEY_ItemTypeText)) {
            text = info_.recognized ? info_.format + L" archive" : L"Unrecognized archive";
        } else if (IsEqualPropertyKey(key, PKEY_Subject)) {
            text = L"Entries: " + info_.entries + L"; Files: " + info_.files + L"; Folders: " + info_.folders +
                L"; Compressed: " + info_.compressed + L"; Uncompressed: " + info_.uncompressed +
                L"; Ratio: " + info_.ratio;
        } else if (IsEqualPropertyKey(key, PKEY_Comment)) {
            text = L"Format: " + info_.format + L"; Size: " + info_.size +
                L"; Compression: " + info_.methods +
                L"; Encrypted entries: " + info_.encryption +
                L"; Multipart: " + info_.multipart +
                L"; Archive comment: " + info_.comment +
                L"; Integrity: Not tested";
        } else {
            return S_OK;
        }

        const size_t bytes = (text.size() + 1) * sizeof(wchar_t);
        value->pwszVal = static_cast<PWSTR>(CoTaskMemAlloc(bytes));
        if (!value->pwszVal) return E_OUTOFMEMORY;
        memcpy(value->pwszVal, text.c_str(), bytes);
        value->vt = VT_LPWSTR;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetValue(REFPROPERTYKEY, REFPROPVARIANT) override {
        return E_ACCESSDENIED;
    }
    HRESULT STDMETHODCALLTYPE Commit() override {
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE IsPropertyWritable(REFPROPERTYKEY) override {
        return S_FALSE;
    }

private:
    std::atomic<ULONG> refs_{1};
    HRESULT loadResult_{E_PENDING};
    static const PROPERTYKEY keys_[4];
};

const PROPERTYKEY PropertyHandler::keys_[4] = {
    PKEY_Title,
    PKEY_Subject,
    PKEY_Comment,
    PKEY_ItemTypeText
};

class PropertyHandlerFactory final : public IClassFactory {
public:
    PropertyHandlerFactory() { ++g_objects; }
    ~PropertyHandlerFactory() { --g_objects; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid == IID_IUnknown || iid == IID_IClassFactory) *out = static_cast<IClassFactory*>(this);
        else return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG remaining = --refs_;
        if (!remaining) delete this;
        return remaining;
    }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** out) override {
        if (outer) return CLASS_E_NOAGGREGATION;
        auto instance = new (std::nothrow) PropertyHandler();
        if (!instance) return E_OUTOFMEMORY;
        HRESULT hr = instance->QueryInterface(iid, out);
        instance->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override {
        if (lock) ++g_locks;
        else --g_locks;
        return S_OK;
    }
private:
    std::atomic<ULONG> refs_{1};
};

class HandlerFactory final : public IClassFactory {
public:
    explicit HandlerFactory(bool preview) : preview_(preview) { ++g_objects; }
    ~HandlerFactory() { --g_objects; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER; *out = nullptr;
        if (iid == IID_IUnknown || iid == IID_IClassFactory) *out = static_cast<IClassFactory*>(this);
        else return E_NOINTERFACE;
        AddRef(); return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override { ULONG n = --refs_; if (!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** out) override {
        if (outer) return CLASS_E_NOAGGREGATION;
        IUnknown* instance = preview_ ? static_cast<IUnknown*>(static_cast<IPreviewHandler*>(new (std::nothrow) PreviewHandler()))
                                     : static_cast<IUnknown*>(static_cast<IThumbnailProvider*>(new (std::nothrow) ThumbnailHandler()));
        if (!instance) return E_OUTOFMEMORY;
        HRESULT hr = instance->QueryInterface(iid, out);
        instance->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override { if (lock) ++g_locks; else --g_locks; return S_OK; }
private:
    std::atomic<ULONG> refs_{1};
    bool preview_;
};
}

extern "C" long ArcaPreviewObjectCount() { return g_objects.load() + g_locks.load(); }

extern "C" HRESULT ArcaCreateThumbnailFactory(REFIID iid, void** out) {
    auto factory = new (std::nothrow) HandlerFactory(false);
    if (!factory) return E_OUTOFMEMORY;
    HRESULT hr = factory->QueryInterface(iid, out);
    factory->Release();
    return hr;
}

extern "C" HRESULT ArcaCreatePreviewFactory(REFIID iid, void** out) {
    auto factory = new (std::nothrow) HandlerFactory(true);
    if (!factory) return E_OUTOFMEMORY;
    HRESULT hr = factory->QueryInterface(iid, out);
    factory->Release();
    return hr;
}


extern "C" HRESULT ArcaCreatePropertyFactory(REFIID iid, void** out) {
    auto factory = new (std::nothrow) PropertyHandlerFactory();
    if (!factory) return E_OUTOFMEMORY;
    HRESULT hr = factory->QueryInterface(iid, out);
    factory->Release();
    return hr;
}
