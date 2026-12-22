#!/bin/bash
# Prova il server Git con il client vero.
# $1 = indirizzo di base, $2 = repo locale da caricare. I repo big, nuovo e vuoto devono esistere, vuoti;
# in big il branch "vietato" deve essere protetto.
U=$1; SRC=$2; W=$(mktemp -d); cd $W; export GIT_TERMINAL_PROMPT=0
export GIT_AUTHOR_NAME=t GIT_AUTHOR_EMAIL=t@t GIT_COMMITTER_NAME=t GIT_COMMITTER_EMAIL=t@t
ok(){ echo "OK   $1"; }; ko(){ echo "::error title=Git::$1"; F=1; }
t(){ local n=$1; shift; if "$@" >out.txt 2>&1; then ok "$n"; else ko "$n"; tail -5 out.txt; fi; }
n(){ local n=$1; shift; if "$@" >out.txt 2>&1; then ko "$n (doveva fallire)"; else ok "$n"; fi; }
R=$U/big.git
git clone -q --bare "$SRC" src.git; git -C src.git remote remove origin
t "push completo" timeout 600 git -C src.git push -q $R '+refs/heads/*:refs/heads/*' '+refs/tags/*:refs/tags/*'
B=$(git -C src.git symbolic-ref --short HEAD)
t "clone mirror" timeout 600 git clone -q --mirror $R c1.git
t "fsck" git -C c1.git fsck --full
[ "$(git -C src.git for-each-ref --format='%(objectname) %(refname)')" = "$(git -C c1.git for-each-ref --format='%(objectname) %(refname)')" ] && ok "stessi riferimenti" || ko "riferimenti diversi"
t "clone depth 1" git clone -q --depth 1 -b $B $R s1; [ "$(git -C s1 rev-list --count HEAD)" = 1 ] && ok "1 commit" || ko "depth"
t "fsck shallow" git -C s1 fsck
t "deepen 5" git -C s1 fetch -q --depth 5; [ "$(git -C s1 rev-list --first-parent --count HEAD)" = 5 ] && ok "5 commit" || ko "deepen $(git -C s1 rev-list --first-parent --count HEAD)"
t "unshallow" git -C s1 fetch -q --unshallow; [ "$(git -C s1 rev-list --count HEAD)" = "$(git -C src.git rev-list --count $B)" ] && ok "storia completa" || ko "unshallow"
t "fsck dopo unshallow" git -C s1 fsck
t "clone di lavoro" git clone -q -b $B $R w1; t "secondo clone" git clone -q -b $B $R w2
(cd w1; echo ciao > nuovo.txt; mkdir -p a/b; echo x > a/b/c; git add .; git commit -qm uno; echo due >> nuovo.txt; git commit -qam due; git tag -am v v-test)
t "push incrementale" git -C w1 push -q origin $B v-test
git -C w2 fetch origin > f.txt 2>&1 && ok "fetch incrementale" || ko fetch; grep -o 'SorayaGit: [0-9]* objects' f.txt
t "tag seguito" git -C w2 rev-parse v-test; t "merge" git -C w2 merge -q --ff-only origin/$B; t "fsck w2" git -C w2 fsck
(cd w2; echo a > w2.txt; git add .; git commit -qm w2); (cd w1; echo b > w1.txt; git add .; git commit -qm w1); t "push w2" git -C w2 push -q origin $B
n "push non fast-forward rifiutato" git -C w1 push -q origin $B
t "force push" git -C w1 push -q -f origin $B
t "pull rebase" git -C w2 pull -q --rebase origin $B
t "nuovo branch" git -C w1 push -q origin HEAD:refs/heads/altro/x; n "conflitto a e a/b" git -C w1 push -q origin HEAD:refs/heads/altro
t "cancella branch" git -C w1 push -q origin :altro/x
n "branch vietato" git -C w1 push origin HEAD:refs/heads/vietato; grep -q 'direct pushes' out.txt && ok "messaggio rifiuto" || ko messaggio
S=$(git -C w1 rev-parse HEAD~1); git init -q f1; t "fetch per sha" git -C f1 fetch -q --depth 1 $R $S
n "sha inesistente" git -C f1 fetch -q $R 1234567890123456789012345678901234567890
git init -q -b main e1; (cd e1; head -c 3000000 /dev/urandom > bin; : > vuoto; git add .; git commit -qm bin); t "repo nuovo, file binario" git -C e1 push -q $U/nuovo.git main
t "clone nuovo" git clone -q $U/nuovo.git e2; cmp e1/bin e2/bin && ok "file identico" || ko "file"
[ "$(git -C e2 branch --show-current)" = main ] && ok "HEAD main" || ko HEAD
t "clone vuoto" git clone -q $U/vuoto.git v1
t "ls-remote v2" git -c protocol.version=2 ls-remote $R
rm -rf $W; exit ${F:-0}
