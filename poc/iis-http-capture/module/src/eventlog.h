#pragma once
namespace capture
{
// Writes one Application event log entry (source "DatadogHttpCapture") the first time an error
// type is reported in this process. Messages must not contain header values or bodies.
void ReportErrorOnce(const char* errorType, const char* message);
}
