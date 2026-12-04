// Drop handler: files dragged onto a .zip, .7z or .tar in File Explorer are added to it by Arca.
//
// Explorer loads this per archive (IPersistFile::Load names the archive), asks it whether a drag may land
// (DragEnter/DragOver) and hands it the drop. Nothing is changed here: the dropped paths go to a list file and
// Arca.exe --drop-onto "<archive>" "<list>" does the adding in its own window, with its password, replace and
// progress handling. Registered per user by Arca (FileAssociations.DropHandlerPlan) as a classic in-proc server.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <shlobj.h>
#include <shellapi.h>
#include <atomic>
#include <new>
#include <string>
#include <vector>

namespace {
// Must stay in step with FileAssociations.DropHandlerClsid in Arca.Core.
const CLSID DropId = { 0x71f39f42, 0x2a4b, 0x4b8c, {0x91,0x6e,0x7c,0x3b,0x4a,0x88,0x11,0x12} };

std::atomic<long> g_dropObjects{0};

std::wstring ArcaExecutable() {
    wchar_t value[MAX_PATH * 4]{};
    DWORD bytes = sizeof(value);
    if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\Arca\\Shell", L"Executable",
        RRF_RT_REG_SZ, nullptr, value, &bytes) != ERROR_SUCCESS) return {};
    return value;
}

std::wstring Quoted(const std::wstring& value) {
    std::wstring out = L"\"";
    size_t slashes = 0;
    for (wchar_t ch : value) {
        if (ch == L'\\') { ++slashes; continue; }
        if (ch == L'"') { out.append(slashes * 2 + 1, L'\\'); out.push_back(ch); slashes = 0; continue; }
        out.append(slashes, L'\\');
        slashes = 0;
        out.push_back(ch);
    }
    out.append(slashes * 2, L'\\');
    out.push_back(L'"');
    return out;
}

bool EndsWithNoCase(const std::wstring& text, const wchar_t* suffix) {
    const size_t n = wcslen(suffix);
    return text.size() >= n && _wcsicmp(text.c_str() + text.size() - n, suffix) == 0;
}

// The formats Arca can change in place (ArchiveEditor.WhyNotEditable); anything else refuses the drop, so the
// pointer says no rather than Arca opening only to explain. Arca still checks the archive itself (multi-part sets).
bool CanAddTo(const std::wstring& archive) {
    return EndsWithNoCase(archive, L".zip") || EndsWithNoCase(archive, L".7z") || EndsWithNoCase(archive, L".tar");
}

std::vector<std::wstring> DroppedPaths(IDataObject* data) {
    std::vector<std::wstring> paths;
    if (!data) return paths;
    FORMATETC format{ CF_HDROP, nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL };
    STGMEDIUM medium{};
    if (FAILED(data->GetData(&format, &medium))) return paths;
    if (auto drop = static_cast<HDROP>(GlobalLock(medium.hGlobal))) {
        const UINT count = DragQueryFileW(drop, 0xFFFFFFFF, nullptr, 0);
        for (UINT i = 0; i < count; ++i) {
            const UINT length = DragQueryFileW(drop, i, nullptr, 0);
            std::wstring path(length + 1, L'\0');
            DragQueryFileW(drop, i, path.data(), length + 1);
            path.resize(length);
            if (!path.empty()) paths.push_back(path);
        }
        GlobalUnlock(medium.hGlobal);
    }
    ReleaseStgMedium(&medium);
    return paths;
}

bool HasFiles(IDataObject* data) {
    FORMATETC format{ CF_HDROP, nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL };
    return data && data->QueryGetData(&format) == S_OK;
}

// UTF-16 with a byte order mark, one path per line: Arca.Core's DropList reads exactly this.
std::wstring WriteList(const std::vector<std::wstring>& paths) {
    wchar_t temp[MAX_PATH + 1]{};
    if (!GetTempPathW(MAX_PATH, temp)) return {};
    std::wstring folder = std::wstring(temp) + L"Arca";
    CreateDirectoryW(folder.c_str(), nullptr);
    std::wstring file = folder + L"\\drop-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()) + L".txt";
    HANDLE handle = CreateFileW(file.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_TEMPORARY, nullptr);
    if (handle == INVALID_HANDLE_VALUE) return {};
    std::wstring content(1, static_cast<wchar_t>(0xFEFF));
    for (const auto& path : paths) { content += path; content += L"\r\n"; }
    DWORD written = 0;
    const DWORD bytes = static_cast<DWORD>(content.size() * sizeof(wchar_t));
    const BOOL ok = WriteFile(handle, content.data(), bytes, &written, nullptr) && written == bytes;
    CloseHandle(handle);
    if (!ok) { DeleteFileW(file.c_str()); return {}; }
    return file;
}

class DropTarget final : public IDropTarget, public IPersistFile {
public:
    DropTarget() { ++g_dropObjects; }
    ~DropTarget() { --g_dropObjects; }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid == IID_IUnknown || iid == IID_IDropTarget) *out = static_cast<IDropTarget*>(this);
        else if (iid == IID_IPersistFile || iid == IID_IPersist) *out = static_cast<IPersistFile*>(this);
        else return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override { ULONG n = --refs_; if (!n) delete this; return n; }

    // IPersist / IPersistFile: Explorer tells the handler which archive is the drop target.
    HRESULT STDMETHODCALLTYPE GetClassID(CLSID* id) override { if (!id) return E_POINTER; *id = DropId; return S_OK; }
    HRESULT STDMETHODCALLTYPE IsDirty() override { return S_FALSE; }
    HRESULT STDMETHODCALLTYPE Load(LPCOLESTR file, DWORD) override {
        if (!file) return E_INVALIDARG;
        archive_ = file;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Save(LPCOLESTR, BOOL) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE SaveCompleted(LPCOLESTR) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetCurFile(LPOLESTR* file) override {
        if (!file) return E_POINTER;
        *file = static_cast<LPOLESTR>(CoTaskMemAlloc((archive_.size() + 1) * sizeof(wchar_t)));
        if (!*file) return E_OUTOFMEMORY;
        memcpy(*file, archive_.c_str(), (archive_.size() + 1) * sizeof(wchar_t));
        return S_OK;
    }

    // IDropTarget
    HRESULT STDMETHODCALLTYPE DragEnter(IDataObject* data, DWORD, POINTL, DWORD* effect) override {
        if (!effect) return E_INVALIDARG;
        accept_ = CanAddTo(archive_) && HasFiles(data) && !ArcaExecutable().empty();
        *effect = accept_ ? (*effect & DROPEFFECT_COPY) : DROPEFFECT_NONE;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE DragOver(DWORD, POINTL, DWORD* effect) override {
        if (!effect) return E_INVALIDARG;
        *effect = accept_ ? (*effect & DROPEFFECT_COPY) : DROPEFFECT_NONE;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE DragLeave() override { accept_ = false; return S_OK; }
    HRESULT STDMETHODCALLTYPE Drop(IDataObject* data, DWORD, POINTL, DWORD* effect) override {
        if (!effect) return E_INVALIDARG;
        *effect = DROPEFFECT_NONE;
        if (!accept_) return S_OK;
        accept_ = false;

        std::vector<std::wstring> paths;
        for (auto& path : DroppedPaths(data))
            if (_wcsicmp(path.c_str(), archive_.c_str()) != 0) paths.push_back(path); // never into itself
        if (paths.empty()) return S_OK;

        const std::wstring exe = ArcaExecutable();
        const std::wstring list = WriteList(paths);
        if (exe.empty() || list.empty()) return E_FAIL;

        std::wstring command = Quoted(exe) + L" --drop-onto " + Quoted(archive_) + L" " + Quoted(list);
        std::vector<wchar_t> mutableCommand(command.c_str(), command.c_str() + command.size() + 1);
        STARTUPINFOW startup{}; startup.cb = sizeof(startup);
        PROCESS_INFORMATION process{};
        if (!CreateProcessW(exe.c_str(), mutableCommand.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &process)) {
            const DWORD error = GetLastError();
            DeleteFileW(list.c_str());
            return HRESULT_FROM_WIN32(error);
        }
        // Arca's window comes to the front rather than flashing behind Explorer.
        AllowSetForegroundWindow(process.dwProcessId);
        CloseHandle(process.hThread);
        CloseHandle(process.hProcess);
        *effect = DROPEFFECT_COPY;
        return S_OK;
    }

private:
    std::atomic<ULONG> refs_{1};
    std::wstring archive_;
    bool accept_ = false;
};

class DropFactory final : public IClassFactory {
public:
    DropFactory() { ++g_dropObjects; }
    ~DropFactory() { --g_dropObjects; }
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
        auto target = new (std::nothrow) DropTarget();
        if (!target) return E_OUTOFMEMORY;
        HRESULT hr = target->QueryInterface(iid, out);
        target->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override { if (lock) ++g_dropObjects; else --g_dropObjects; return S_OK; }
private:
    std::atomic<ULONG> refs_{1};
};
}

extern "C" long ArcaDropObjectCount() { return g_dropObjects.load(); }

extern "C" bool ArcaIsDropHandler(REFCLSID clsid) { return IsEqualCLSID(clsid, DropId) != FALSE; }

extern "C" HRESULT ArcaCreateDropFactory(REFIID iid, void** out) {
    auto factory = new (std::nothrow) DropFactory();
    if (!factory) return E_OUTOFMEMORY;
    HRESULT hr = factory->QueryInterface(iid, out);
    factory->Release();
    return hr;
}
