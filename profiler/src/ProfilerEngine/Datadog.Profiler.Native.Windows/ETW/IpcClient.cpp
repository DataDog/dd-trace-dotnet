// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "IpcClient.h"
#include <iostream>
#include <sstream>

IpcClient::IpcClient()
{
    _pLogger = nullptr;
    _hPipe = nullptr;
}

IpcClient::IpcClient(std::shared_ptr<IIpcLogger> pLogger, HANDLE hPipe)
{
    _pLogger = std::move(pLogger);
    _hPipe = hPipe;
}

IpcClient::~IpcClient()
{
    Disconnect();
}

bool IpcClient::Disconnect()
{
    HANDLE hPipe = _hPipe;
    _hPipe = nullptr;
    if (hPipe == nullptr)
    {
        return false;
    }

    return ::CloseHandle(hPipe);
}


std::unique_ptr<IpcClient> IpcClient::Connect(std::shared_ptr<IIpcLogger> pLogger, const std::string& portName, uint32_t timeoutMS)
{
    HANDLE hPipe = GetEndPoint(pLogger.get(), portName, timeoutMS);
    if (hPipe == INVALID_HANDLE_VALUE)
    {
        if (pLogger != nullptr)
        {
            DWORD lastError = ::GetLastError();
            std::ostringstream builder;
            builder << "Impossible to connect to " << portName << " (" << lastError << ")";
            pLogger->Error(builder.str());
        }
        return nullptr;
    }

    if (pLogger != nullptr)
    {
        std::ostringstream builder;
        builder << "Pipe to  " << portName << " has been created";
        pLogger->Info(builder.str());
    }
    return std::make_unique<IpcClient>(std::move(pLogger), hPipe);
 }

uint32_t IpcClient::Send(PVOID pBuffer, uint32_t bufferSize)
 {
    DWORD writtenSize;
    if (!::WriteFile(_hPipe, pBuffer, bufferSize, &writtenSize, nullptr))
    {
        auto lastError = ShowLastError("Failed to write to pipe");
        return lastError;
    }

    // this might hang
    //::FlushFileBuffers(_hPipe);

    return (bufferSize == writtenSize) ? NamedPipesCode::Success : NamedPipesCode::MissingData;
 }

uint32_t IpcClient::Read(PVOID pBuffer, uint32_t bufferSize, uint32_t* pReadSize)
{
    DWORD readSize = 0;
    BOOL success = ::ReadFile(_hPipe, pBuffer, bufferSize, &readSize, nullptr);
    if (pReadSize != nullptr)
    {
        *pReadSize = readSize;
    }

    if (success)
    {
        if ((readSize != 0) && (readSize != bufferSize))
        {
            return NamedPipesCode::MissingData;
        }

        return NamedPipesCode::Success;
    }

    DWORD lastError = ::GetLastError();
    if (lastError == ERROR_PIPE_NOT_CONNECTED)
    {
        return NamedPipesCode::NotConnected;
    }
    else if (lastError == ERROR_BROKEN_PIPE)
    {
        return NamedPipesCode::Broken;
    }
    else if (lastError == ERROR_MORE_DATA)
    {
        // the message is larger than the buffer: the first bufferSize bytes have been read
        return NamedPipesCode::MoreData;
    }
    else
    {
        ShowLastError("Failed to read result", lastError);

        // TODO: would it be possible that bufferSize != readSize (and readSize != 0)?
        return lastError;
    }
}

HANDLE IpcClient::GetEndPoint(IIpcLogger* pLogger, const std::string& portName, uint16_t timeoutMS)
{
    if (pLogger != nullptr)
    {
        std::ostringstream builder;
        builder << "Waiting for " << portName << " endpoint...";
        pLogger->Info(builder.str());
    }

    auto success = ::WaitNamedPipeA(portName.c_str(), timeoutMS);
    if (!success)
    {
        if (pLogger != nullptr)
        {
            auto error = ::GetLastError();
            std::ostringstream builder;
            builder << "WaitNamedPipe(" << portName << ") failed with error " << error;
            pLogger->Error(builder.str());
        }

        return INVALID_HANDLE_VALUE;
    }

    if (pLogger != nullptr)
    {
        std::ostringstream builder;
        builder << "Opening " << portName << " pipe...";
        pLogger->Info(builder.str());
    }

    // SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS prevents a malicious process that squats the
    // well-known pipe name from impersonating this (potentially high-privilege) process via
    // ImpersonateNamedPipeClient. Without it, the connection defaults to SecurityImpersonation.
    HANDLE hPipe = ::CreateFileA(
        portName.c_str(),
        GENERIC_READ | GENERIC_WRITE,
        0,
        nullptr,
        OPEN_EXISTING,
        SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS | FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH,
        nullptr);

    if (hPipe != INVALID_HANDLE_VALUE)
    {
        // read whole messages: a reply larger than the read buffer fails with ERROR_MORE_DATA instead of
        // being silently split (the Agent, the profiler and the test tools create message-type pipes)
        DWORD mode = PIPE_READMODE_MESSAGE;
        if (!::SetNamedPipeHandleState(hPipe, &mode, nullptr, nullptr) && (pLogger != nullptr))
        {
            auto error = ::GetLastError();
            std::ostringstream builder;
            builder << "Failed to set the message read mode on " << portName << " (" << error << ")";
            pLogger->Warn(builder.str());
        }
    }

    return hPipe;
}

uint32_t IpcClient::ShowLastError(const char* message, uint32_t lastError)
{
    if (_pLogger != nullptr)
    {
        std::ostringstream builder;
        builder << message << " (" << lastError << ")";
        _pLogger->Error(builder.str());
    }

    return lastError;
}
