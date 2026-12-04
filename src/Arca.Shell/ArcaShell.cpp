#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <algorithm>
#include <cstring>
#include <shobjidl.h>
#include <shellapi.h>
#include <string>
#include <vector>
#include <atomic>
#include <new>

extern "C" long ArcaPreviewObjectCount();
extern "C" HRESULT ArcaCreateThumbnailFactory(REFIID iid, void** out);
extern "C" HRESULT ArcaCreatePreviewFactory(REFIID iid, void** out);
extern "C" HRESULT ArcaCreatePropertyFactory(REFIID iid, void** out);
extern "C" long ArcaDropObjectCount();
extern "C" bool ArcaIsDropHandler(REFCLSID clsid);
extern "C" HRESULT ArcaCreateDropFactory(REFIID iid, void** out);

namespace {
enum class CommandKind { Root, ExtractHere, ExtractTo, Open, Create, CreateZip, CreateSevenZip, PortaSearch };
const CLSID RootId = { 0x71f39f31, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x01} };
const CLSID HereId = { 0x71f39f32, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x02} };
const CLSID ToId   = { 0x71f39f33, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x03} };
const CLSID OpenId = { 0x71f39f34, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x04} };
const CLSID CreateId = { 0x71f39f35, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x05} };
const CLSID ThumbnailId = { 0x71f39f36, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x06} };
const CLSID PreviewId   = { 0x71f39f37, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x07} };
const CLSID PropertyId  = { 0x71f39f38, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x08} };
const CLSID PortaSearchId = { 0x71f39f39, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x09} };
const CLSID CreateZipId = { 0x71f39f40, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x10} };
const CLSID CreateSevenZipId = { 0x71f39f41, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x11} };
std::atomic<long> g_objects{0};
std::atomic<long> g_locks{0};

bool KindForId(REFCLSID id, CommandKind* kind) {
    if (IsEqualCLSID(id, RootId)) *kind = CommandKind::Root;
    else if (IsEqualCLSID(id, HereId)) *kind = CommandKind::ExtractHere;
    else if (IsEqualCLSID(id, ToId)) *kind = CommandKind::ExtractTo;
    else if (IsEqualCLSID(id, OpenId)) *kind = CommandKind::Open;
    else if (IsEqualCLSID(id, CreateId)) *kind = CommandKind::Create;
    else if (IsEqualCLSID(id, PortaSearchId)) *kind = CommandKind::PortaSearch;
    else if (IsEqualCLSID(id, CreateZipId)) *kind = CommandKind::CreateZip;
    else if (IsEqualCLSID(id, CreateSevenZipId)) *kind = CommandKind::CreateSevenZip;
    else return false;
    return true;
}

CLSID IdForKind(CommandKind kind) {
    switch (kind) {
    case CommandKind::Root: return RootId;
    case CommandKind::ExtractHere: return HereId;
    case CommandKind::ExtractTo: return ToId;
    case CommandKind::Open: return OpenId;
    case CommandKind::PortaSearch: return PortaSearchId;
    case CommandKind::CreateZip: return CreateZipId;
    case CommandKind::CreateSevenZip: return CreateSevenZipId;
    default: return CreateId;
    }
}

std::wstring ReadArcaPath() {
    wchar_t value[MAX_PATH * 4]{};
    DWORD bytes = sizeof(value);
    if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\Arca\\Shell", L"Executable",
        RRF_RT_REG_SZ, nullptr, value, &bytes) != ERROR_SUCCESS) return {};
    return value;
}

bool PortaSearchAvailable() {
    HKEY key = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Classes\\stirling-porta", 0, KEY_READ, &key) != ERROR_SUCCESS)
        return false;
    RegCloseKey(key);
    return true;
}

std::wstring UrlEncode(const std::wstring& value) {
    if (value.empty()) return {};
    int size = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, value.c_str(), -1, nullptr, 0, nullptr, nullptr);
    if (size <= 1) return {};
    std::string utf8(static_cast<size_t>(size), '\0');
    WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, value.c_str(), -1, utf8.data(), size, nullptr, nullptr);
    utf8.pop_back();
    const char hex[] = "0123456789ABCDEF";
    std::wstring encoded;
    for (unsigned char ch : utf8) {
        if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
            (ch >= '0' && ch <= '9') || ch == '-' || ch == '_' || ch == '.' || ch == '~') {
            encoded.push_back(static_cast<wchar_t>(ch));
        } else {
            encoded.push_back(L'%');
            encoded.push_back(hex[ch >> 4]);
            encoded.push_back(hex[ch & 0x0f]);
        }
    }
    return encoded;
}

std::wstring SearchTermForPath(const std::wstring& path) {
    const auto slash = path.find_last_of(L"\\/");
    std::wstring name = slash == std::wstring::npos ? path : path.substr(slash + 1);
    const DWORD attributes = GetFileAttributesW(path.c_str());
    const bool directory = attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY);
    if (!directory) {
        const auto dot = name.find_last_of(L'.');
        if (dot != std::wstring::npos && dot > 0) name.resize(dot);
    }
    return name;
}

std::wstring Quote(const std::wstring& value) {
    std::wstring out = L"\"";
    size_t slashes = 0;
    for (wchar_t ch : value) {
        if (ch == L'\\') { ++slashes; continue; }
        if (ch == L'"') {
            out.append(slashes * 2 + 1, L'\\');
            out.push_back(ch);
            slashes = 0;
            continue;
        }
        out.append(slashes, L'\\');
        slashes = 0;
        out.push_back(ch);
    }
    out.append(slashes * 2, L'\\');
    out.push_back(L'"');
    return out;
}

HRESULT CopyText(const std::wstring& value, LPWSTR* result) {
    if (!result) return E_POINTER;
    *result = static_cast<LPWSTR>(CoTaskMemAlloc((value.size() + 1) * sizeof(wchar_t)));
    if (!*result) return E_OUTOFMEMORY;
    memcpy(*result, value.c_str(), (value.size() + 1) * sizeof(wchar_t));
    return S_OK;
}

class ArcaCommand final : public IExplorerCommand {
public:
    explicit ArcaCommand(CommandKind kind) : kind_(kind) { ++g_objects; }
    ~ArcaCommand() { --g_objects; }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid == IID_IUnknown || iid == IID_IExplorerCommand) {
            *out = static_cast<IExplorerCommand*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG n = --refs_;
        if (!n) delete this;
        return n;
    }
    HRESULT STDMETHODCALLTYPE GetTitle(IShellItemArray*, LPWSTR* title) override {
        switch (kind_) {
        case CommandKind::Root: return CopyText(L"Arca", title);
        case CommandKind::ExtractHere: return CopyText(L"Extract here", title);
        case CommandKind::ExtractTo: return CopyText(L"Extract to a folder", title);
        case CommandKind::Open: return CopyText(L"Open in Arca", title);
        case CommandKind::PortaSearch: return CopyText(L"Search this name in Porta", title);
        case CommandKind::CreateZip: return CopyText(L"Create ZIP with Arca", title);
        case CommandKind::CreateSevenZip: return CopyText(L"Create 7z with Arca", title);
        default: return CopyText(L"Create archive with Arca…", title);
        }
    }
    HRESULT STDMETHODCALLTYPE GetIcon(IShellItemArray*, LPWSTR* icon) override {
        auto exe = ReadArcaPath();
        return CopyText(exe.empty() ? L"shell32.dll,0" : L"\"" + exe + L"\",0", icon);
    }
    HRESULT STDMETHODCALLTYPE GetToolTip(IShellItemArray*, LPWSTR* tip) override {
        return CopyText(kind_ == CommandKind::PortaSearch ? L"Search this file or folder name using Porta's apps, games, tools, recent files and Ocula people results" : L"Open or create archives with Arca", tip);
    }
    HRESULT STDMETHODCALLTYPE GetCanonicalName(GUID* guid) override {
        if (!guid) return E_POINTER;
        *guid = IdForKind(kind_);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* state) override {
        if (!state) return E_POINTER;
        *state = ECS_HIDDEN;
        if (!items) return S_OK;

        DWORD count = 0;
        HRESULT hr = items->GetCount(&count);
        if (FAILED(hr) || count == 0) return S_OK;
        if (kind_ == CommandKind::PortaSearch && (count != 1 || !PortaSearchAvailable())) return S_OK;

        // These verbs only operate on filesystem paths. Hide them for virtual shell items
        // (Libraries, search results without a backing path, This PC, and similar objects).
        for (DWORD i = 0; i < count; ++i) {
            IShellItem* item = nullptr;
            hr = items->GetItemAt(i, &item);
            if (FAILED(hr) || !item) return S_OK;
            PWSTR path = nullptr;
            hr = item->GetDisplayName(SIGDN_FILESYSPATH, &path);
            item->Release();
            if (FAILED(hr) || !path) return S_OK;
            CoTaskMemFree(path);
        }

        *state = ECS_ENABLED;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Invoke(IShellItemArray* items, IBindCtx*) override {
        if (kind_ == CommandKind::Root) return E_NOTIMPL;
        if (!items) return E_INVALIDARG;
        auto exe = ReadArcaPath();
        if (exe.empty()) return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);

        DWORD count = 0;
        HRESULT hr = items->GetCount(&count);
        if (FAILED(hr) || count == 0) return E_INVALIDARG;
        std::vector<std::wstring> paths;
        paths.reserve(count);
        for (DWORD i = 0; i < count; ++i) {
            IShellItem* item = nullptr;
            hr = items->GetItemAt(i, &item);
            if (FAILED(hr) || !item) return FAILED(hr) ? hr : E_FAIL;
            PWSTR path = nullptr;
            hr = item->GetDisplayName(SIGDN_FILESYSPATH, &path);
            item->Release();
            if (FAILED(hr) || !path) return FAILED(hr) ? hr : E_FAIL;
            paths.emplace_back(path);
            CoTaskMemFree(path);
        }

        if (kind_ == CommandKind::PortaSearch) {
            if (paths.size() != 1) return E_INVALIDARG;
            auto term = SearchTermForPath(paths.front());
            if (term.empty()) return E_INVALIDARG;
            auto uri = L"stirling-porta://search?q=" + UrlEncode(term);
            auto result = reinterpret_cast<INT_PTR>(ShellExecuteW(nullptr, L"open", uri.c_str(), nullptr, nullptr, SW_SHOWNORMAL));
            if (result > 32) return S_OK;
            DWORD error = GetLastError();
            return HRESULT_FROM_WIN32(error ? error : ERROR_NO_ASSOCIATION);
        }

        auto launch = [&exe](const std::wstring& arguments) -> HRESULT {
            std::wstring command = Quote(exe) + L" " + arguments;
            std::vector<wchar_t> mutableCommand(command.c_str(), command.c_str() + command.size() + 1);
            STARTUPINFOW startup{}; startup.cb = sizeof(startup);
            PROCESS_INFORMATION process{};
            if (!CreateProcessW(exe.c_str(), mutableCommand.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &process))
                return HRESULT_FROM_WIN32(GetLastError());
            CloseHandle(process.hThread);
            CloseHandle(process.hProcess);
            return S_OK;
        };

        // Arca has one archive browser per window. Opening a multi-selection starts one
        // window per archive instead of silently dropping every item after the first.
        if (kind_ == CommandKind::Open) {
            for (const auto& path : paths) {
                hr = launch(Quote(path));
                if (FAILED(hr)) return hr;
            }
            return S_OK;
        }

        std::wstring args;
        switch (kind_) {
        case CommandKind::ExtractHere: args = L"e"; break;
        case CommandKind::ExtractTo: args = L"x"; break;
        case CommandKind::CreateZip: args = L"zip"; break;
        case CommandKind::CreateSevenZip: args = L"7z"; break;
        default: args = L"a"; break;
        }
        // CreateProcess rejects command lines over 32,767 characters, so a very large selection goes out in
        // several launches; Arca gathers the paths from each launch into one window.
        const size_t maxArguments = 30000;
        const std::wstring verb = args;
        for (const auto& path : paths) {
            auto quoted = Quote(path);
            if (args.size() > verb.size() && args.size() + 1 + quoted.size() > maxArguments) {
                hr = launch(args);
                if (FAILED(hr)) return hr;
                args = verb;
            }
            args += L" " + quoted;
        }
        return launch(args);
    }
    HRESULT STDMETHODCALLTYPE GetFlags(EXPCMDFLAGS* flags) override {
        if (!flags) return E_POINTER;
        *flags = kind_ == CommandKind::Root ? ECF_HASSUBCOMMANDS : ECF_DEFAULT;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE EnumSubCommands(IEnumExplorerCommand** commands) override;

private:
    std::atomic<ULONG> refs_{1};
    CommandKind kind_;
};

class CommandEnumerator final : public IEnumExplorerCommand {
public:
    CommandEnumerator() : kinds_{CommandKind::ExtractHere, CommandKind::ExtractTo, CommandKind::Open} { ++g_objects; }
    ~CommandEnumerator() { --g_objects; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid == IID_IUnknown || iid == IID_IEnumExplorerCommand) { *out = static_cast<IEnumExplorerCommand*>(this); AddRef(); return S_OK; }
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override { ULONG n = --refs_; if (!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE Next(ULONG count, IExplorerCommand** out, ULONG* fetched) override {
        if (!out || (count != 1 && !fetched)) return E_POINTER;
        ULONG n = 0;
        while (n < count && position_ < 3) {
            out[n] = new (std::nothrow) ArcaCommand(kinds_[position_++]);
            if (!out[n]) break;
            ++n;
        }
        if (fetched) *fetched = n;
        return n == count ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Skip(ULONG count) override { position_ = std::min<ULONG>(3, position_ + count); return position_ == 3 ? S_FALSE : S_OK; }
    HRESULT STDMETHODCALLTYPE Reset() override { position_ = 0; return S_OK; }
    HRESULT STDMETHODCALLTYPE Clone(IEnumExplorerCommand** out) override {
        if (!out) return E_POINTER;
        auto copy = new (std::nothrow) CommandEnumerator();
        if (!copy) return E_OUTOFMEMORY;
        copy->position_ = position_;
        *out = copy;
        return S_OK;
    }
private:
    std::atomic<ULONG> refs_{1};
    CommandKind kinds_[3];
    ULONG position_{0};
};

HRESULT ArcaCommand::EnumSubCommands(IEnumExplorerCommand** commands) {
    if (!commands) return E_POINTER;
    *commands = nullptr;
    if (kind_ != CommandKind::Root) return E_NOTIMPL;
    *commands = new (std::nothrow) CommandEnumerator();
    return *commands ? S_OK : E_OUTOFMEMORY;
}

class ClassFactory final : public IClassFactory {
public:
    explicit ClassFactory(CommandKind kind) : kind_(kind) { ++g_objects; }
    ~ClassFactory() { --g_objects; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid == IID_IUnknown || iid == IID_IClassFactory) { *out = static_cast<IClassFactory*>(this); AddRef(); return S_OK; }
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override { ULONG n = --refs_; if (!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** out) override {
        if (outer) return CLASS_E_NOAGGREGATION;
        auto command = new (std::nothrow) ArcaCommand(kind_);
        if (!command) return E_OUTOFMEMORY;
        HRESULT hr = command->QueryInterface(iid, out);
        command->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override { if (lock) ++g_locks; else --g_locks; return S_OK; }
private:
    std::atomic<ULONG> refs_{1};
    CommandKind kind_;
};
}

extern "C" BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(instance);
    return TRUE;
}

// The Windows SDK declares DllCanUnloadNow and DllGetClassObject with
// its own linkage. Give the implementations private C-linkage names and
// export the COM-required names as linker aliases to avoid redeclaration
// conflicts while preserving the standard in-proc server entry points.
extern "C" HRESULT WINAPI ArcaDllCanUnloadNow() {
    return g_objects.load() == 0 && g_locks.load() == 0 && ArcaPreviewObjectCount() == 0 && ArcaDropObjectCount() == 0 ? S_OK : S_FALSE;
}

extern "C" HRESULT WINAPI ArcaDllGetClassObject(REFCLSID clsid, REFIID iid, void** out) {
    if (IsEqualCLSID(clsid, ThumbnailId)) return ArcaCreateThumbnailFactory(iid, out);
    if (IsEqualCLSID(clsid, PreviewId)) return ArcaCreatePreviewFactory(iid, out);
    if (IsEqualCLSID(clsid, PropertyId)) return ArcaCreatePropertyFactory(iid, out);
    if (ArcaIsDropHandler(clsid)) return ArcaCreateDropFactory(iid, out);
    CommandKind kind;
    if (!KindForId(clsid, &kind)) return CLASS_E_CLASSNOTAVAILABLE;
    auto factory = new (std::nothrow) ClassFactory(kind);
    if (!factory) return E_OUTOFMEMORY;
    HRESULT hr = factory->QueryInterface(iid, out);
    factory->Release();
    return hr;
}

