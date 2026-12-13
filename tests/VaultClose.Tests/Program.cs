using WinVal.Shared;

int probe = 0, dismount = 0;
bool present = true;
bool IsMounted() { probe++; return present; }
bool Dismount() { dismount++; present = false; return true; }
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
}

var guard = new VaultCloseGuard();
Check(guard.TryClose(IsMounted, Dismount) && probe == 0 && dismount == 0,
    "never-unlocked panel does not inspect or dismount an unrelated W: drive");
guard.RecordSuccessfulMount();
present = false;
Check(guard.TryClose(IsMounted, Dismount) && dismount == 0, "already absent drives are not dismounted");
guard.RecordSuccessfulMount();
present = true;
Check(!guard.TryClose(IsMounted, () => false) && present, "busy dismount keeps panel open");
Check(!guard.TryClose(IsMounted, () => true) && present, "success without observed lock is not accepted");
Check(guard.TryClose(IsMounted, Dismount) && dismount == 1 && !present, "successful dismount permits close");
Check(guard.TryClose(IsMounted, Dismount) && dismount == 1, "repeated close does not dismount again");
