/** @file worker_identity.h
 * @brief Resolve the sole network worker in a running controller's private job.
 */
#pragma once
#include "service_identity.h"
#include <stdio.h>

/** @brief The supervisor creates this job exclusively before publishing SERVICE_RUNNING. */
static inline void bb_job_name(wchar_t name[80], DWORD controller) {
    swprintf(name, 80, L"Global\\BigBrother.Network.v1.%lu", controller);
}

/** @brief Resolve exactly one worker. A stopped or transitioning controller has no trusted worker. */
static inline DWORD bb_network_worker(const wchar_t* service) {
    DWORD owner = bb_service_pid(service);
    if (!owner) {
        return 0;
    }
    wchar_t name[80];
    bb_job_name(name, owner);
    HANDLE job = OpenJobObjectW(JOB_OBJECT_QUERY, FALSE, name);
    if (!job) {
        return 0;
    }
    JOBOBJECT_BASIC_PROCESS_ID_LIST ids;
    BOOL ok = QueryInformationJobObject(job, JobObjectBasicProcessIdList, &ids, sizeof(ids), NULL);
    CloseHandle(job);
    return ok && ids.NumberOfProcessIdsInList == 1 && ids.NumberOfAssignedProcesses == 1 &&
                   bb_service_pid(service) == owner
               ? (DWORD)ids.ProcessIdList[0]
               : 0;
}
