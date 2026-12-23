#define BB_INFRASTRUCTURE
#define main controller_entry
#include "../../controllers/controller.cpp"
#undef main
#include <cassert>

int main(int argc, char** argv) {
    if (argc == 4 && !strcmp(argv[1], "--worker")) {
        HANDLE started = (HANDLE)strtoull(argv[2], nullptr, 10);
        HANDLE stop = (HANDLE)strtoull(argv[3], nullptr, 10);
        if (!SetEvent(started)) {
            return 1;
        }
        return WaitForSingleObject(stop, 15000) == WAIT_OBJECT_0 ? 0 : 2;
    }
    bb::EnforcementChannel publisher, subscriber, duplicate;
    DWORD id = GetCurrentProcessId();
    assert(publisher.open(id, true));
    assert(!duplicate.open(id, true));
    assert(subscriber.open(id, false));
    assert(subscriber.get()->firewall == 1);
    uint32_t version = 0;
    std::string rules;
    assert(publisher.get()->processes.publish("sample.exe"));
    assert(subscriber.get()->processes.read(version, rules) && rules == "sample.exe");
    assert(!subscriber.get()->processes.read(version, rules));
    assert(publisher.get()->processes.publish(""));
    assert(subscriber.get()->processes.read(version, rules) && rules.empty());

    Handle stop(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    shutdown_event = stop.get();
    auto job = network_job();
    assert(job && !network_job());
    for (int i = 0; i < 2; ++i) {
        JOBOBJECT_BASIC_PROCESS_ID_LIST ids{};
        {
            Worker worker;
            assert(worker.start(job.get()) && worker.alive());
            assert(QueryInformationJobObject(job.get(), JobObjectBasicProcessIdList, &ids, sizeof(ids),
                                             nullptr));
            assert(ids.NumberOfProcessIdsInList == 1 && ids.ProcessIdList[0] != id);
        }
        assert(QueryInformationJobObject(job.get(), JobObjectBasicProcessIdList, &ids, sizeof(ids), nullptr));
        assert(!ids.NumberOfProcessIdsInList);
    }
    puts("PASS: private snapshots, revocation, network worker readiness, job membership and shutdown");
}
