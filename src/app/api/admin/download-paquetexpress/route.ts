import { NextResponse } from "next/server";
import { verifySession, readSessionFromRequest } from "@/lib/auth";

export const runtime = "nodejs";
export const dynamic = "force-dynamic";

// Puente QZ para Paquetexpress: solo tras el candado de admin.
// El .bat redirige el QZ local (8181/8182) de la otra PC al servidor.
const BAT_B64 = "QGVjaG8gb2ZmCmNoY3AgNjUwMDEgPm51bAp0aXRsZSBQdWVudGVaZWJyYSAtIFFaIFRyYXkgcGFyYSBQYXF1ZXRleHByZXNzCm5ldCBzZXNzaW9uID5udWwgMj4mMQppZiAlZXJyb3JsZXZlbCUgbmVxIDAgKAogIGVjaG8gUGlkaWVuZG8gcGVybWlzb3MgZGUgYWRtaW5pc3RyYWRvci4uLgogIHBvd2Vyc2hlbGwgLUNvbW1hbmQgIlN0YXJ0LVByb2Nlc3MgJyV+ZjAnIC1WZXJiIFJ1bkFzIgogIGV4aXQgL2IKKQplY2hvIENvbmVjdGFuZG8gUVogVHJheSBsb2NhbCAoODE4MS84MTgyKSBjb24gbGEgUEMgc2Vydmlkb3IgMTkyLjE2OC44OC44OS4uLgpuZXRzaCBpbnRlcmZhY2UgcG9ydHByb3h5IGRlbGV0ZSB2NHRvdjQgbGlzdGVucG9ydD04MTgxIGxpc3RlbmFkZHJlc3M9MTI3LjAuMC4xID5udWwgMj4mMQpuZXRzaCBpbnRlcmZhY2UgcG9ydHByb3h5IGRlbGV0ZSB2NHRvdjQgbGlzdGVucG9ydD04MTgyIGxpc3RlbmFkZHJlc3M9MTI3LjAuMC4xID5udWwgMj4mMQpuZXRzaCBpbnRlcmZhY2UgcG9ydHByb3h5IGFkZCB2NHRvdjQgbGlzdGVucG9ydD04MTgxIGxpc3RlbmFkZHJlc3M9MTI3LjAuMC4xIGNvbm5lY3Rwb3J0PTkxODEgY29ubmVjdGFkZHJlc3M9MTkyLjE2OC44OC44OQpuZXRzaCBpbnRlcmZhY2UgcG9ydHByb3h5IGFkZCB2NHRvdjQgbGlzdGVucG9ydD04MTgyIGxpc3RlbmFkZHJlc3M9MTI3LjAuMC4xIGNvbm5lY3Rwb3J0PTkxODIgY29ubmVjdGFkZHJlc3M9MTkyLjE2OC44OC44OQplY2hvLgplY2hvIExpc3RvLiBBaG9yYSBhYnJlIFBhcXVldGV4cHJlc3MgeSBtYW5kYSBpbXByaW1pciBsYSBndWlhLgplY2hvIExhIGltcHJlc29yYSBxdWUgZGViZXMgZWxlZ2lyIGVzOiBaRGVzaWduZXIgWkQyMjAtMjAzZHBpIFpQTAplY2hvLgpuZXRzaCBpbnRlcmZhY2UgcG9ydHByb3h5IHNob3cgdjR0b3Y0CmVjaG8uCnBhdXNlCg==";

export async function GET(req: Request) {
  const token = readSessionFromRequest(req);
  if (!verifySession(token)) {
    return NextResponse.json({ error: "No autorizado" }, { status: 401 });
  }
  const data = Buffer.from(BAT_B64, "base64");
  return new Response(data, {
    status: 200,
    headers: {
      "Content-Type": "application/octet-stream",
      "Content-Length": String(data.length),
      "Content-Disposition":
        'attachment; filename="PuenteZebra_QZ_Paquetexpress.bat"',
      "Cache-Control": "no-store",
    },
  });
}
