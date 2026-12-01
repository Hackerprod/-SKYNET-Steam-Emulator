// Frames recorded from the live notification socket (captures 20261130-185123 and 20261130-210405), byte for byte.
// The session id of the first capture and the access token of the second are the placeholders SID and TOKEN below.
export const CAP_WS_SID = "sH4cH58lCnAJpfueACS8";
export const CAP_WS_CLIENT_APP_ID = "b8f08f20-62e2-11f1-b7a5-d5de2c371eac11447";
export const CAP_WS_OPEN_PACKET = `0{"sid":"${CAP_WS_SID}","upgrades":[],"pingInterval":25000,"pingTimeout":20000}`;
export const CAP_WS_NAMESPACE_PACKET = "40";
export const CAP_WS_CONNECTION_PACKET = '42["connection"]';
// What the client sent: pretty-printed JSON with Windows line breaks.
export const CAP_WS_AUTHORIZE_PREFIX = '42[\r\n  "authorize",\r\n  {\r\n    "clientAppId": "';
export const CAP_WS_AUTHORIZE_MIDDLE = '",\r\n    "accessToken": "';
export const CAP_WS_AUTHORIZE_SUFFIX = '",\r\n    "authVersion": "any"\r\n  }\r\n]';
export const CAP_WS_AUTHORIZE_LENGTH = 316;
export const CAP_WS_TOKEN =
    "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJrZXkiOiJxdnE0Y05ZVEp2Zkpqd2VzajdBbFdaIiwiaWF0IjoxNzk2MDkzNDk3LCJleHAiOjE3OTYxNzk4OTd9.2DG9SHxoI9_S6scebc6v5_EkNp37ghe3KMV12dODme4";
export const CAP_WS_AUTHORIZED = `42["authorize",{"result":true,"reason":"successed w/ ${CAP_WS_SID}"}]`;
export const CAP_WS_DENIED = '42["authorize",{"result":false,"reason":"bad gamerId"}]';
export const CAP_WS_DISCONNECT = "41";
export const CAP_WS_CLIENT_PING = "2";
export const CAP_WS_SERVER_PONG = "3";
export const CAP_WS_CLIENT_DISCONNECT = "41{}";
