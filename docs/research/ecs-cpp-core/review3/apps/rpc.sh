# side app method params
p=19100; [ $1 = base ] && p=19101
curl -s -m 60 -X POST http://127.0.0.1:$p/__icicle/rpc$([ -n "$2" ] && echo /$2) -H 'content-type: application/json' -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"$3\",\"params\":${4:-{\}}}"
