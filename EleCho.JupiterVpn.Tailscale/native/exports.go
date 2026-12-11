// JupiterVPN 的 Tailscale 原生库：把 tailscaled 的引擎编进一个 c-shared 动态库，供 .NET 通过 P/Invoke 调用。
//
// 约定：
//   - 本库返回给调用方的内存（字符串、字节数组）都用 malloc 分配，调用方用 JtsFree 释放。
//   - 每个进程只有一个引擎实例。
//   - 事件回调可能在任意线程上被调用，回调里只能复制数据，不能再调用本库的函数。
package main

/*
#include <stdint.h>
#include <stdlib.h>

// kind: 1 = 日志（UTF-8 文本），2 = ipn.Notify（JSON）
typedef void (*jts_event_cb)(void* ctx, int32_t kind, const char* data, int32_t len);

static void jts_invoke(jts_event_cb cb, void* ctx, int32_t kind, const char* data, int32_t len) {
	if (cb) cb(ctx, kind, data, len);
}
*/
import "C"

import (
	"encoding/json"
	"sync"
	"unsafe"

	"tailscale.com/version"
)

const (
	eventLog    = 1
	eventNotify = 2
)

var (
	callbackMu  sync.Mutex
	callbackFn  C.jts_event_cb
	callbackCtx unsafe.Pointer
)

func setCallback(cb C.jts_event_cb, ctx unsafe.Pointer) {
	callbackMu.Lock()
	defer callbackMu.Unlock()
	callbackFn, callbackCtx = cb, ctx
}

// emit 把一个事件交给调用方。数据在回调返回后就释放。
func emit(kind int32, data []byte) {
	callbackMu.Lock()
	defer callbackMu.Unlock()
	if callbackFn == nil || len(data) == 0 {
		return
	}
	p := C.CBytes(data)
	defer C.free(p)
	C.jts_invoke(callbackFn, callbackCtx, C.int32_t(kind), (*C.char)(p), C.int32_t(len(data)))
}

func cError(err error) *C.char {
	if err == nil {
		return nil
	}
	return C.CString(err.Error())
}

// JtsVersion 返回内置的 Tailscale 版本号。
//
//export JtsVersion
func JtsVersion() *C.char {
	return C.CString(version.Long())
}

// JtsFree 释放本库分配并交给调用方的内存。
//
//export JtsFree
func JtsFree(p unsafe.Pointer) {
	C.free(p)
}

// JtsStart 启动引擎。optionsJSON 对应 startOptions。成功返回 NULL，失败返回错误信息。
// 启动后如果之前登录过，会自动恢复连接；否则等调用方通过 LocalAPI 的 start / login-interactive 登录。
//
//export JtsStart
func JtsStart(optionsJSON *C.char, cb C.jts_event_cb, ctx unsafe.Pointer) *C.char {
	var opts startOptions
	if err := json.Unmarshal([]byte(C.GoString(optionsJSON)), &opts); err != nil {
		return cError(err)
	}
	setCallback(cb, ctx)
	if err := startEngine(opts); err != nil {
		setCallback(nil, nil)
		return cError(err)
	}
	return nil
}

// JtsStop 停止引擎，移除网卡、路由和 DNS 设置。成功返回 NULL，失败返回错误信息。
//
//export JtsStop
func JtsStop() *C.char {
	err := stopEngine()
	setCallback(nil, nil)
	return cError(err)
}

// JtsUp 按给定设置连接，相当于 tailscale up。optionsJSON 对应 upOptions。成功返回 NULL，失败返回错误信息。
// 需要登录时，登录链接通过 ipn.Notify 的 BrowseToURL 送出（使用 AuthKey 时不需要）。
//
//export JtsUp
func JtsUp(optionsJSON *C.char) *C.char {
	var opts upOptions
	if err := json.Unmarshal([]byte(C.GoString(optionsJSON)), &opts); err != nil {
		return cError(err)
	}
	return cError(up(opts))
}

// JtsLocalApi 在进程内调用一次 LocalAPI。path 是 /localapi/v0/ 之后的部分（例如 "status"）。
// 返回响应体（长度为 0 时返回 NULL），HTTP 状态码写入 *status。
// 引擎没有启动时 *status 为 0，响应体是错误信息。
//
//export JtsLocalApi
func JtsLocalApi(method, path *C.char, body unsafe.Pointer, bodyLen C.int32_t, status *C.int32_t, respLen *C.int32_t) unsafe.Pointer {
	var reqBody []byte
	if body != nil && bodyLen > 0 {
		reqBody = C.GoBytes(body, C.int(bodyLen))
	}
	code, resp := localAPI(C.GoString(method), C.GoString(path), reqBody)
	*status = C.int32_t(code)
	*respLen = C.int32_t(len(resp))
	if len(resp) == 0 {
		return nil
	}
	return C.CBytes(resp)
}

// JtsFirewallChild 是 Windows 上 "<exe> /firewall {GUID}" 子进程的入口：启用出口节点时，
// Tailscale 会这样重新启动宿主程序来设置 WFP 防火墙。函数一直运行到父进程关闭标准输入，返回进程退出码。
//
//export JtsFirewallChild
func JtsFirewallChild(guid *C.char) C.int32_t {
	return C.int32_t(firewallChild(C.GoString(guid)))
}

func main() {}
