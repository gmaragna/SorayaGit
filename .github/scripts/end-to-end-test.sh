#!/bin/bash
# Avvia l'app su SQL Server, due volte, e la usa con il client git via HTTP e SSH.
# Richiede TEST_SQLSERVER (stringa di connessione senza database) e il container di SQL Server.
SA=$(sed -E 's/.*Password=([^;]+).*/\1/' <<<"$TEST_SQLSERVER")
C=$(docker ps -q --filter ancestor=mcr.microsoft.com/mssql/server:2022-latest | head -1)
sql(){ docker exec "$C" /opt/mssql-tools18/bin/sqlcmd -C -b -h -1 -W -S localhost -U sa -P "$SA" -d "${DB:-SorayaGitE2E}" -Q "SET NOCOUNT ON; SET QUOTED_IDENTIFIER ON; $1"; }
fail(){ echo "::error title=End to end::$1"; F=1; }
report(){ sed ':a;N;$!ba;s/%/%25/g;s/\n/%0A/g;s/^/::error title=App log::/' <<<"$(tr -d '\r' <<<"$1")"; }
export Database__Provider=sqlserver ConnectionStrings__Default="$TEST_SQLSERVER;Database=SorayaGitE2E"
export Git__ProjectRoot="$RUNNER_TEMP/repos" ASPNETCORE_URLS=http://localhost:8080 RESET_ADMIN_PASSWORD=Ci-only-Passw0rd Ssh__DataDir="$RUNNER_TEMP/ssh"
start(){
  env Logging__LogLevel__Microsoft.EntityFrameworkCore=Warning dotnet SorayaGit/bin/Release/net10.0/SorayaGit.dll --contentRoot "$PWD/SorayaGit" >> app.log 2>&1 & PID=$!
  for i in $(seq 60); do curl -fs http://localhost:8080/health >/dev/null && return; sleep 1; done
  fail "the app did not start"; report "$(tail -c 5000 app.log)"; exit 1
}
stop(){ kill $PID; wait $PID; }
start; stop

ssh-keygen -q -t ed25519 -N '' -f key; FP=$(ssh-keygen -lf key.pub | cut -d' ' -f2)
TOKEN=mypg_ci-only-token; HASH=$(printf %s $TOKEN | sha256sum | cut -d' ' -f1)
sql "INSERT PersonalAccessTokens (Username, Name, Token, TokenHash, TokenPrefix, Scopes, CreatedAt, AllowedRoutes) VALUES ('admin','ci','','$HASH','mypg','[]',SYSUTCDATETIME(),'[]')" || fail "token"
sql "INSERT SshKeys (Username, Title, [Key], Fingerprint, CreatedAt) VALUES ('admin','ci','$(cat key.pub)','$FP',SYSUTCDATETIME())" || fail "ssh key"
start
api(){ curl -sS -w '\n%{http_code}\n' -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' "$@"; }
for r in big nuovo vuoto; do api -d "{\"name\":\"$r\"}" http://localhost:8080/api/v1/repos | tail -1 | grep -q 201 || fail "create $r"; done
sql "INSERT BranchProtectionRules (RepoName, BranchPattern, RequirePullRequest, RequiredApprovals, RequireStatusChecks, RequiredStatusChecks, PreventForcePush, PreventDeletion, RequireLinearHistory, RestrictPushes, AllowedPushUsers, RequireCodeOwnersApproval, RequireSignedCommits, ProtectedFilePatterns, CreatedAt, UpdatedAt) VALUES ('big','vietato',1,0,0,'[]',0,0,0,1,'[]',0,0,'[]',SYSUTCDATETIME(),SYSUTCDATETIME())" || fail "rule"

U=http://admin:Ci-only-Passw0rd@localhost:8080/git
git config --global push.negotiate false
bash .github/scripts/git-protocol-test.sh $U "$PWD" || F=1
[ -z "$(ls "$RUNNER_TEMP/repos" 2>/dev/null)" ] || fail "something was written to the repository folder: $(ls -A "$RUNNER_TEMP/repos")"
git ls-remote http://localhost:8080/git/big.git </dev/null >/dev/null 2>&1; git push http://localhost:8080/git/big.git HEAD:refs/heads/anonimo </dev/null >/dev/null 2>&1 && fail "anonymous push accepted"

echo "--- pages"
for p in / /repo/big /repo/big/commits /explore /search?q=GitStorage /repo/big/insights; do
  code=$(curl -s -o page.html -w '%{http_code}' "http://localhost:8080$p"); echo "$code $p"; [ "$code" -lt 500 ] || fail "page $p: $code"; done
echo "--- API"; for p in branches commits contents; do api http://localhost:8080/api/v1/repos/big/$p | tail -c 300; done
sql "UPDATE SystemSettings SET EnableBuiltInSshServer = 1, SshServerPort = 2222"
stop; start

echo "--- SSH"
export GIT_SSH_COMMAND="ssh -i $PWD/key -p 2222 -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o IdentitiesOnly=yes -o LogLevel=ERROR"
for i in $(seq 40); do nc -z localhost 2222 && break; sleep 1; done
timeout 60 git clone -q ssh://admin@localhost:2222/nuovo.git "$RUNNER_TEMP/s1" || { fail "ssh clone"
  report "$(sql "SELECT EnableBuiltInSshServer, SshServerPort FROM SystemSettings"; grep -i ssh app.log | tail -20; timeout 20 ssh -v -i key -p 2222 -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o IdentitiesOnly=yes admin@localhost "git-upload-pack 'nuovo.git'" </dev/null 2>&1 | tail -c 2500)"; }
(cd "$RUNNER_TEMP/s1" && git config user.name t && git config user.email t@t && echo via-ssh > ssh.txt && git add . && git commit -qm ssh && timeout 60 git push -q origin HEAD) || fail "ssh push"
git clone -q $U/nuovo.git "$RUNNER_TEMP/s2" && [ -f "$RUNNER_TEMP/s2/ssh.txt" ] || fail "ssh push not visible over http"

timeout 120 git push -q ssh://admin@localhost:2222/vuoto.git HEAD:refs/heads/main || fail "large ssh push"
timeout 120 git clone -q --bare ssh://admin@localhost:2222/vuoto.git "$RUNNER_TEMP/s3" && git -C "$RUNNER_TEMP/s3" fsck || fail "large ssh clone"

echo "--- line index"
DB=SorayaGitE2E_vuoto; N=$(git rev-list --count --first-parent HEAD)
for i in $(seq 90); do [ "$(sql 'SELECT COUNT(*) FROM CodeCommits' | tr -d '[:space:]')" = "$N" ] && break; sleep 1; done
echo "indexed after ${i}s: $(sql 'SELECT COUNT(*), SUM(CASE WHEN CancelCorrelationId IS NULL THEN 1 ELSE 0 END) FROM CodeLines') lines, $(sql "SELECT SUM(reserved_page_count)*8/1024 FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID('CodeLines')") MB"
for f in README.md SorayaGit/Program.cs; do
  [ "$(sql "SELECT COUNT(*) FROM vw_Blame WHERE Path = '$f'" | tr -d '[:space:]')" = "$(git show HEAD:$f | awk 'END{print NR}')" ] || fail "line index of $f"
done
sql "EXEC usp_HotSpots 3; EXEC usp_CodeOwners; EXEC usp_FindLines 'mypersonalgit', '%.cs', 1, 2" | cut -c1-220
DB=SorayaGitE2E_big
echo "--- SQL"; sql "EXEC usp_Statistics; SELECT TOP 3 Path, Size FROM fn_Files('develop'); EXEC usp_Log 'develop', 3" | cut -c1-200
stop
echo "--- log"; grep -vE '^\s+(at|---)|^info:' app.log | head -c 6000
# Fermare l'app interrompe i workflow in corso: quegli errori sono attesi
if grep -vE '^fail: SorayaGit.Data.WorkflowRunnerService' app.log | grep -qE '^Warning:|Unhandled exception|^fail:'; then
  report "$(grep -vE '^fail: SorayaGit.Data.WorkflowRunnerService' app.log | grep -E -A6 '^Warning:|Unhandled exception|^fail:' | head -c 5000)"; F=1
fi
exit ${F:-0}
