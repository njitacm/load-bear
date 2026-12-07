package main

/*
#cgo LDFLAGS: -lsqlite3
#include <sqlite3.h>
#include <stdlib.h>
static int bindtext(sqlite3_stmt *s,int i,const char *v,int n){return sqlite3_bind_text(s,i,v,n,SQLITE_TRANSIENT);}
*/
import "C"
import (
	"fmt"
	"unsafe"
)

type database struct {
	p     *C.sqlite3
	stmts map[string]*C.sqlite3_stmt
}
type rows struct {
	db *database
	p  *C.sqlite3_stmt
}

func openDB(path string) (*database, error) {
	c := C.CString(path)
	defer C.free(unsafe.Pointer(c))
	d := &database{stmts: make(map[string]*C.sqlite3_stmt)}
	if C.sqlite3_open_v2(c, &d.p, C.SQLITE_OPEN_READWRITE|C.SQLITE_OPEN_FULLMUTEX, nil) != C.SQLITE_OK {
		return nil, d.err()
	}
	return d, nil
}
func (d *database) err() error { return fmt.Errorf("sqlite: %s", C.GoString(C.sqlite3_errmsg(d.p))) }
func (d *database) query(sql string, args ...any) (*rows, error) {
	p := d.stmts[sql]
	if p == nil {
		c := C.CString(sql)
		rc := C.sqlite3_prepare_v2(d.p, c, -1, &p, nil)
		C.free(unsafe.Pointer(c))
		if rc != C.SQLITE_OK {
			return nil, d.err()
		}
		d.stmts[sql] = p
	}
	r := &rows{d, p}
	for i, a := range args {
		var rc C.int
		switch v := a.(type) {
		case int64:
			rc = C.sqlite3_bind_int64(p, C.int(i+1), C.sqlite3_int64(v))
		case string:
			c := C.CString(v)
			rc = C.bindtext(p, C.int(i+1), c, C.int(len(v)))
			C.free(unsafe.Pointer(c))
		default:
			r.close()
			return nil, fmt.Errorf("unsupported bind %T", v)
		}
		if rc != C.SQLITE_OK {
			e := d.err()
			r.close()
			return nil, e
		}
	}
	return r, nil
}
func (r *rows) next() (bool, error) {
	switch C.sqlite3_step(r.p) {
	case C.SQLITE_ROW:
		return true, nil
	case C.SQLITE_DONE:
		return false, nil
	default:
		return false, r.db.err()
	}
}
func (r *rows) i(n int) int64 { return int64(C.sqlite3_column_int64(r.p, C.int(n))) }
func (r *rows) s(n int) string {
	p := C.sqlite3_column_text(r.p, C.int(n))
	return C.GoStringN((*C.char)(unsafe.Pointer(p)), C.sqlite3_column_bytes(r.p, C.int(n)))
}
func (r *rows) close() { C.sqlite3_reset(r.p); C.sqlite3_clear_bindings(r.p) }
func (d *database) exec(sql string, args ...any) error {
	r, e := d.query(sql, args...)
	if e != nil {
		return e
	}
	defer r.close()
	for {
		ok, e := r.next()
		if e != nil || !ok {
			return e
		}
	}
}
func (d *database) changes() int64 { return int64(C.sqlite3_changes(d.p)) }
func (d *database) lastID() int64  { return int64(C.sqlite3_last_insert_rowid(d.p)) }
