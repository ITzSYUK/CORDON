#include <windows.h>
#include <shellapi.h>

#include <algorithm>
#include <cstdint>
#include <cwchar>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <memory>
#include <optional>
#include <stdexcept>
#include <string>
#include <string_view>
#include <type_traits>
#include <vector>

#include <usvfs.h>

namespace fs = std::filesystem;

namespace
{
#pragma comment(lib, "shell32.lib")

constexpr std::uint32_t ConfigMagic = 0x32534656; // VFS2
constexpr std::uint32_t VirtualExecutableConfigMagic = 0x33534656; // VFS3
constexpr std::uint32_t ConfigMagicV4 = 0x34534656; // VFS4
constexpr std::uint32_t VirtualExecutableConfigMagicV4 = 0x35534656; // VFS5
constexpr std::uint32_t MaxMappingCount = 4000000;
constexpr std::uintmax_t MaxLogFileBytes = 2 * 1024 * 1024;

struct Mapping
{
  std::uint32_t kind{};
  std::wstring source;
  std::wstring destination;
  unsigned int flags{};
};

struct Config
{
  bool startFromVirtualPath{};
  bool debugMode{};
  bool logToConsole{};
  std::string instanceName;
  std::wstring executable;
  std::wstring arguments;
  std::wstring workingDirectory;
  std::wstring diagnosticLogPath;
  std::vector<Mapping> mappings;
};

struct DiagnosticLog
{
  fs::path path;
  std::ofstream output;
  std::vector<char> buffer = std::vector<char>(8192, '\0');
};

struct ProcessList
{
  fs::path configurationPath;
  std::optional<std::vector<DWORD>> published;
};

using UniqueHandle = std::unique_ptr<void, decltype(&CloseHandle)>;

struct StartedProcess
{
  UniqueHandle process{nullptr, CloseHandle};
  UniqueHandle startErrorReader{nullptr, CloseHandle};
  DWORD error{};
};

std::uint8_t readUInt8(std::ifstream& input)
{
  std::uint8_t value{};
  input.read(reinterpret_cast<char*>(&value), sizeof(value));
  if (!input) {
    throw std::runtime_error("Unexpected end of USVFS host configuration");
  }

  return value;
}

std::uint32_t readUInt32(std::ifstream& input)
{
  std::uint32_t value{};
  input.read(reinterpret_cast<char*>(&value), sizeof(value));
  if (!input) {
    throw std::runtime_error("Unexpected end of USVFS host configuration");
  }

  return value;
}

std::string readUtf8(std::ifstream& input)
{
  const auto size = readUInt32(input);
  if (size > 16 * 1024 * 1024) {
    throw std::runtime_error("Invalid string size in USVFS host configuration");
  }

  std::string value(size, '\0');
  input.read(value.data(), static_cast<std::streamsize>(size));
  if (!input) {
    throw std::runtime_error("Unexpected end of USVFS host configuration string");
  }

  return value;
}

std::wstring fromUtf8(const std::string& value)
{
  if (value.empty()) {
    return {};
  }

  const int size = MultiByteToWideChar(
      CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), nullptr, 0);
  if (size <= 0) {
    throw std::runtime_error("Invalid UTF-8 in USVFS host configuration");
  }

  std::wstring result(size, L'\0');
  MultiByteToWideChar(
      CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), result.data(), size);
  return result;
}

Config readConfig(const fs::path& path)
{
  std::ifstream input(path, std::ios::binary);
  if (!input) {
    throw std::runtime_error("Failed to open USVFS host configuration");
  }

  const auto magic = readUInt32(input);
  const bool isV4 = magic == ConfigMagicV4 || magic == VirtualExecutableConfigMagicV4;
  if (magic != ConfigMagic && magic != VirtualExecutableConfigMagic && !isV4) {
    throw std::runtime_error("Unsupported USVFS host configuration format");
  }

  Config config;
  config.startFromVirtualPath =
      magic == VirtualExecutableConfigMagic || magic == VirtualExecutableConfigMagicV4;
  config.instanceName = readUtf8(input);
  config.executable = fromUtf8(readUtf8(input));
  config.arguments = fromUtf8(readUtf8(input));
  config.workingDirectory = fromUtf8(readUtf8(input));
  config.diagnosticLogPath = fromUtf8(readUtf8(input));
  if (isV4) {
    config.debugMode = readUInt8(input) != 0;
    config.logToConsole = readUInt8(input) != 0;
  } else {
    config.logToConsole = config.diagnosticLogPath.empty();
  }

  const auto mappingCount = readUInt32(input);
  if (mappingCount > MaxMappingCount) {
    throw std::runtime_error("Invalid mapping count in USVFS host configuration");
  }

  config.mappings.reserve(mappingCount);
  for (std::uint32_t index = 0; index < mappingCount; ++index) {
    Mapping mapping;
    mapping.kind = readUInt32(input);
    if (mapping.kind != 0 && mapping.kind != 1) {
      throw std::runtime_error("Unsupported USVFS mapping kind: " + std::to_string(mapping.kind));
    }
    mapping.flags = readUInt32(input);
    mapping.source = fromUtf8(readUtf8(input));
    mapping.destination = fromUtf8(readUtf8(input));
    config.mappings.push_back(std::move(mapping));
  }

  return config;
}

std::wstring quote(const std::wstring& value)
{
  std::wstring result = L"\"";
  std::size_t backslashes = 0;
  for (const wchar_t character : value) {
    if (character == L'\\') {
      ++backslashes;
      continue;
    }

    if (character == L'\"') {
      result.append(backslashes * 2 + 1, L'\\');
      result.push_back(character);
      backslashes = 0;
      continue;
    }

    result.append(backslashes, L'\\');
    backslashes = 0;
    result.push_back(character);
  }

  result.append(backslashes * 2, L'\\');
  result.push_back(L'\"');
  return result;
}

StartedProcess startHookedProcess(const Config& config, const fs::path& hostPath)
{
  StartedProcess started;
  HANDLE writer = nullptr;
  UniqueHandle startErrorWriter{nullptr, CloseHandle};
  std::vector<unsigned char> attributeBuffer;
  std::unique_ptr<std::remove_pointer_t<LPPROC_THREAD_ATTRIBUTE_LIST>,
                  decltype(&DeleteProcThreadAttributeList)> attributes{nullptr, DeleteProcThreadAttributeList};
  STARTUPINFOEXW startup{};
  startup.StartupInfo.cb = sizeof(STARTUPINFOW);
  DWORD creationFlags = 0;
  auto executable = config.executable;
  auto arguments = config.arguments;
  auto workingDirectory = config.workingDirectory;
  if (config.startFromVirtualPath) {
    // Report CreateProcess failures separately from the game's exit code.
    SECURITY_ATTRIBUTES security{sizeof(SECURITY_ATTRIBUTES), nullptr, TRUE};
    HANDLE reader = nullptr;
    if (!CreatePipe(&reader, &writer, &security, 0)) {
      throw std::runtime_error("Failed to create virtual executable status pipe: " + std::to_string(GetLastError()));
    }
    started.startErrorReader.reset(reader);
    startErrorWriter.reset(writer);

    SIZE_T size = 0;
    InitializeProcThreadAttributeList(nullptr, 1, 0, &size);
    attributeBuffer.resize(size);
    auto list = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attributeBuffer.data());
    if (!InitializeProcThreadAttributeList(list, 1, 0, &size)) {
      throw std::runtime_error("Failed to initialize the USVFS launch helper: " + std::to_string(GetLastError()));
    }
    attributes.reset(list);
    if (!UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, &writer, sizeof(writer),
                                   nullptr, nullptr)) {
      throw std::runtime_error("Failed to pass the virtual executable status pipe: " + std::to_string(GetLastError()));
    }
    startup.StartupInfo.cb = sizeof(startup);
    startup.lpAttributeList = list;
    creationFlags = EXTENDED_STARTUPINFO_PRESENT;
    executable = hostPath.wstring();
    workingDirectory = hostPath.parent_path().wstring();
    arguments = L"--launch " + std::to_wstring(reinterpret_cast<std::uintptr_t>(writer)) + L" " +
        quote(config.workingDirectory) + L" " + quote(config.executable) + L" " + quote(config.arguments);
  }

  std::wstring commandLine = quote(executable);
  if (!arguments.empty()) {
    commandLine += L" " + arguments;
  }
  PROCESS_INFORMATION process{};
  if (!usvfsCreateProcessHooked(executable.c_str(), commandLine.data(), nullptr, nullptr,
                               config.startFromVirtualPath, creationFlags, nullptr,
                               workingDirectory.c_str(), &startup.StartupInfo, &process)) {
    started.error = GetLastError();
    return started;
  }
  CloseHandle(process.hThread);
  started.process.reset(process.hProcess);
  return started;
}

DWORD readVirtualStartError(HANDLE reader)
{
  if (reader == nullptr) {
    return ERROR_SUCCESS;
  }
  DWORD error = ERROR_SUCCESS;
  DWORD bytesRead = 0;
  if (ReadFile(reader, &error, sizeof(error), &bytesRead, nullptr) &&
      bytesRead == sizeof(error)) {
    return error;
  }
  throw std::runtime_error("Failed to read virtual executable start status");
}

int launchVirtualExecutable(HANDLE startErrorWriter, const wchar_t* workingDirectory,
                            const wchar_t* executable, const wchar_t* arguments)
{
  UniqueHandle writer{startErrorWriter, CloseHandle};
  std::wstring commandLine = quote(executable);
  if (*arguments) {
    commandLine += L" ";
    commandLine += arguments;
  }

  STARTUPINFOW startup{};
  startup.cb = sizeof(startup);
  PROCESS_INFORMATION process{};
  if (!CreateProcessW(executable, commandLine.data(), nullptr, nullptr, FALSE, 0,
                      nullptr, workingDirectory, &startup, &process)) {
    const DWORD error = GetLastError();
    DWORD bytesWritten = 0;
    WriteFile(writer.get(), &error, sizeof(error), &bytesWritten, nullptr);
    return static_cast<int>(error);
  }

  const DWORD success = ERROR_SUCCESS;
  DWORD bytesWritten = 0;
  WriteFile(writer.get(), &success, sizeof(success), &bytesWritten, nullptr);
  writer.reset();
  CloseHandle(process.hThread);
  DWORD exitCode;
  if (WaitForSingleObject(process.hProcess, INFINITE) != WAIT_OBJECT_0 ||
      !GetExitCodeProcess(process.hProcess, &exitCode)) {
    exitCode = GetLastError();
  }
  CloseHandle(process.hProcess);
  return static_cast<int>(exitCode);
}

void prepareLogFile(const fs::path& path)
{
  fs::create_directories(path.parent_path());
  std::error_code error;
  if (!fs::exists(path, error) || fs::file_size(path, error) < MaxLogFileBytes) {
    return;
  }

  const fs::path oldPath = path.parent_path() /
      (path.stem().wstring() + L".old" + path.extension().wstring());
  fs::remove(oldPath, error);
  error.clear();
  fs::rename(path, oldPath, error);
}

void openDiagnosticLog(DiagnosticLog& log, const fs::path& path)
{
  log.path = path;
  prepareLogFile(path);
  log.output.open(path, std::ios::binary | std::ios::app);
}

void rotateDiagnosticLog(DiagnosticLog& log)
{
  log.output.close();
  prepareLogFile(log.path);
  log.output.clear();
  log.output.open(log.path, std::ios::binary | std::ios::app);
}

void drainLogs(DiagnosticLog* log, bool drainAll = false)
{
  if (log == nullptr || !log->output) {
    return;
  }

  constexpr int maxMessagesPerPass = 4096;
  const int maxMessages = drainAll ? 1000000 : maxMessagesPerPass;
  if (log->buffer.size() < 8192) {
    log->buffer.resize(8192, '\0');
  }
  for (int messageIndex = 0;
       messageIndex < maxMessages && usvfsGetLogMessages(log->buffer.data(), log->buffer.size(), false);
       ++messageIndex) {
    const auto position = log->output.tellp();
    if (position >= 0 && static_cast<std::uintmax_t>(position) >= MaxLogFileBytes) {
      rotateDiagnosticLog(*log);
      if (!log->output) {
        return;
      }
    }
    log->output << log->buffer.data() << '\n';
  }
  log->output.flush();
}

fs::path processListPath(const fs::path& configurationPath)
{
  fs::path result = configurationPath;
  result += L".pids";
  return result;
}

fs::path errorFilePath(const fs::path& configurationPath)
{
  fs::path result = configurationPath;
  result += L".error";
  return result;
}

void writeHostErrorFile(const fs::path& configurationPath, const std::string& message)
{
  if (configurationPath.empty()) {
    return;
  }
  const auto target = errorFilePath(configurationPath);
  const auto temp = fs::path(target.wstring() + L".tmp");
  std::ofstream output(temp, std::ios::binary | std::ios::trunc);
  if (!output) {
    return;
  }
  output << message;
  output.close();
  if (output) {
    MoveFileExW(temp.c_str(), target.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH);
  } else {
    std::error_code error;
    fs::remove(temp, error);
  }
}

void publishProcessIds(ProcessList& processList)
{
  std::vector<DWORD> processIds;
  constexpr int maxAttempts = 5;
  bool queried = false;
  for (int attempt = 0; attempt < maxAttempts; ++attempt) {
    std::size_t count = 0;
    if (!usvfsGetVFSProcessList(&count, nullptr)) {
      return;
    }

    processIds.resize(count);
    if (count == 0) {
      queried = true;
      break;
    }

    const auto capacity = count + 8;
    processIds.resize(capacity);
    std::size_t actual = capacity;
    if (usvfsGetVFSProcessList(&actual, processIds.data()) && actual <= capacity) {
      processIds.resize(actual);
      queried = true;
      break;
    }
  }

  if (!queried) {
    return;
  }

  std::sort(processIds.begin(), processIds.end());
  processIds.erase(std::unique(processIds.begin(), processIds.end()), processIds.end());
  if (processList.published && *processList.published == processIds) {
    return;
  }

  // A failed write may invalidate the previous snapshot.
  processList.published.reset();
  const auto targetPath = processListPath(processList.configurationPath);
  const auto tempPath = fs::path(targetPath.wstring() + L".tmp");
  std::ofstream output(tempPath, std::ios::binary | std::ios::trunc);
  for (const DWORD processId : processIds) {
    output << processId << '\n';
  }
  output.close();
  if (output && MoveFileExW(
                    tempPath.c_str(),
                    targetPath.c_str(),
                    MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
    processList.published = std::move(processIds);
  } else {
    std::error_code error;
    fs::remove(tempPath, error);
  }
}

void waitForProcess(
    HANDLE process,
    DiagnosticLog* diagnosticLog,
    ProcessList* processList = nullptr)
{
  int processListPolls = 0;
  while (true) {
    const DWORD waitResult = WaitForSingleObject(process, 25);
    if (waitResult == WAIT_OBJECT_0) {
      break;
    }
    if (waitResult != WAIT_TIMEOUT) {
      throw std::runtime_error(
          "WaitForSingleObject failed: " + std::to_string(GetLastError()));
    }

    drainLogs(diagnosticLog);
    if (processList != nullptr && ++processListPolls == 20) {
      publishProcessIds(*processList);
      processListPolls = 0;
    }
  }
  drainLogs(diagnosticLog);
}

void waitForVfsProcessTree(DiagnosticLog* diagnosticLog, ProcessList& processList)
{
  // Launchers such as Gunslinger Play.exe exit immediately after spawning the
  // actual game. Keep the controller alive until every hooked descendant exits.
  constexpr int requiredEmptyPolls = 10;
  int emptyPolls = 0;
  int processListPolls = 0;
  while (emptyPolls < requiredEmptyPolls) {
    std::size_t processCount = 0;
    if (!usvfsGetVFSProcessList(&processCount, nullptr)) {
      throw std::runtime_error(
          "usvfsGetVFSProcessList failed: " + std::to_string(GetLastError()));
    }

    emptyPolls = processCount == 0 ? emptyPolls + 1 : 0;
    if (++processListPolls == 5 || processCount == 0) {
      publishProcessIds(processList);
      processListPolls = 0;
    }
    drainLogs(diagnosticLog);
    Sleep(100);
  }
}

int runElevated(const fs::path& executablePath, const fs::path& configurationPath)
{
  const auto executable = fs::absolute(executablePath).wstring();
  const auto parameters = L"--elevated " + quote(configurationPath.wstring());
  const auto workingDirectory = fs::path(executable).parent_path().wstring();
  SHELLEXECUTEINFOW startInfo{};
  startInfo.cbSize = sizeof(startInfo);
  startInfo.fMask = SEE_MASK_NOCLOSEPROCESS;
  startInfo.lpVerb = L"runas";
  startInfo.lpFile = executable.c_str();
  startInfo.lpParameters = parameters.c_str();
  startInfo.lpDirectory = workingDirectory.c_str();
  startInfo.nShow = SW_HIDE;
  if (!ShellExecuteExW(&startInfo) || startInfo.hProcess == nullptr) {
    throw std::runtime_error(
        "Failed to elevate USVFS x86 host: " + std::to_string(GetLastError()));
  }

  waitForProcess(startInfo.hProcess, nullptr);
  DWORD exitCode = 1;
  if (!GetExitCodeProcess(startInfo.hProcess, &exitCode)) {
    const DWORD error = GetLastError();
    CloseHandle(startInfo.hProcess);
    throw std::runtime_error(
        "Failed to read elevated USVFS x86 host exit code: " + std::to_string(error));
  }

  CloseHandle(startInfo.hProcess);
  return static_cast<int>(exitCode);
}
}

int wmain(int argc, wchar_t* argv[])
{
  if (argc == 6 && std::wstring_view(argv[1]) == L"--launch") {
    wchar_t* end = nullptr;
    const auto writer = std::wcstoul(argv[2], &end, 10);
    if (!writer || *end) {
      return 10;
    }
    return launchVirtualExecutable(reinterpret_cast<HANDLE>(writer), argv[3], argv[4], argv[5]);
  }

  const bool elevatedRetry = argc == 3 && std::wstring_view(argv[1]) == L"--elevated";
  if (argc != 2 && !elevatedRetry) {
    std::cerr << "Usage: StalkerModLauncher.UsvfsX86Host.exe <configuration>\n";
    return 10;
  }

  DiagnosticLog diagnosticLog;
  const fs::path configurationPath(argv[elevatedRetry ? 2 : 1]);
  try {
    const auto config = readConfig(configurationPath);
    if (!config.diagnosticLogPath.empty()) {
      openDiagnosticLog(diagnosticLog, fs::path(config.diagnosticLogPath));
    }
    std::unique_ptr<usvfsParameters, decltype(&usvfsFreeParameters)> parameters(
        usvfsCreateParameters(), &usvfsFreeParameters);
    if (!parameters) {
      throw std::runtime_error("usvfsCreateParameters returned null");
    }

    usvfsSetInstanceName(parameters.get(), config.instanceName.c_str());
    usvfsSetDebugMode(parameters.get(), config.debugMode);
    usvfsSetLogLevel(parameters.get(), config.debugMode ? LogLevel::Debug : LogLevel::Info);
    usvfsSetCrashDumpType(parameters.get(), CrashDumpsType::None);
    usvfsSetCrashDumpPath(parameters.get(), "");
    usvfsInitLogging(config.diagnosticLogPath.empty() ? config.logToConsole : false);

    if (!usvfsCreateVFS(parameters.get())) {
      throw std::runtime_error("usvfsCreateVFS failed");
    }

    usvfsClearVirtualMappings();
    for (const auto& mapping : config.mappings) {
      BOOL mapped = FALSE;
      if (mapping.kind == 0) {
        mapped = usvfsVirtualLinkDirectoryStatic(
            mapping.source.c_str(), mapping.destination.c_str(), mapping.flags);
      } else if (mapping.kind == 1) {
        mapped = usvfsVirtualLinkFile(
            mapping.source.c_str(), mapping.destination.c_str(), mapping.flags);
      } else {
        throw std::runtime_error("Unsupported USVFS mapping kind: " + std::to_string(mapping.kind));
      }
      if (!mapped) {
        throw std::runtime_error("USVFS x86 host mapping failed");
      }
    }

    wchar_t moduleBuffer[MAX_PATH]{};
    const DWORD moduleLength = GetModuleFileNameW(nullptr, moduleBuffer, MAX_PATH);
    if (moduleLength == 0 || moduleLength >= MAX_PATH) {
      throw std::runtime_error("GetModuleFileNameW failed: " + std::to_string(GetLastError()));
    }
    const fs::path hostPath(moduleBuffer, moduleBuffer + moduleLength);
    auto started = startHookedProcess(config, hostPath);
    DWORD startError = started.error;
    DWORD exitCode = 1;
    bool ranProcessTreeWait = false;
    if (started.process) {
      ProcessList processList{configurationPath};
      publishProcessIds(processList);
      auto* log = diagnosticLog.output.is_open() ? &diagnosticLog : nullptr;
      waitForProcess(started.process.get(), log, &processList);
      if (!GetExitCodeProcess(started.process.get(), &exitCode)) {
        throw std::runtime_error("Failed to read USVFS process exit code: " + std::to_string(GetLastError()));
      }
      startError = readVirtualStartError(started.startErrorReader.get());
      if (startError == ERROR_SUCCESS) {
        waitForVfsProcessTree(log, processList);
        ranProcessTreeWait = true;
      }
    }

    const bool needsElevation = startError == ERROR_ELEVATION_REQUIRED && !elevatedRetry;
    if (startError != ERROR_SUCCESS && !needsElevation) {
      throw std::runtime_error("Failed to start USVFS target: " + std::to_string(startError));
    }
    usvfsDisconnectVFS();
    drainLogs(diagnosticLog.output.is_open() ? &diagnosticLog : nullptr, true);
    if (needsElevation) {
      if (diagnosticLog.output.is_open()) {
        diagnosticLog.output << "Target requires elevation; restarting USVFS x86 host as administrator.\n";
        diagnosticLog.output.close();
      }
      return runElevated(hostPath, configurationPath);
    }
    (void)ranProcessTreeWait;
    return static_cast<int>(exitCode);
  } catch (const std::exception& exception) {
    std::cerr << "USVFS x86 host failed: " << exception.what() << "\n";
    if (diagnosticLog.output.is_open()) {
      diagnosticLog.output << "USVFS x86 host failed: " << exception.what() << '\n';
    }
    writeHostErrorFile(configurationPath, exception.what());
    usvfsDisconnectVFS();
    drainLogs(diagnosticLog.output.is_open() ? &diagnosticLog : nullptr, true);
    return 20;
  }
}
