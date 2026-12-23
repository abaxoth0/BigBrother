package main

import (
	"fmt"
	"testing"

	"golang.org/x/sys/windows"
)

func TestWorkerIdentity(t *testing.T) {
	pid := windows.GetCurrentProcessId()
	name, err := windows.UTF16PtrFromString(fmt.Sprintf(`Global\BigBrother.Network.v1.%d`, pid))
	if err != nil {
		t.Fatal(err)
	}
	job, err := windows.CreateJobObject(nil, name)
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(job)
	if inFirewallJob(pid, pid) {
		t.Fatal("unassigned process accepted")
	}
	if err := windows.AssignProcessToJobObject(job, windows.CurrentProcess()); err != nil {
		t.Fatal(err)
	}
	if !inFirewallJob(pid, pid) || inFirewallJob(0, pid) || inFirewallJob(pid, 0) {
		t.Fatal("worker ownership mismatch")
	}
}
