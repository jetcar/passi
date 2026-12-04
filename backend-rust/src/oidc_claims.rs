//! IdentityModel 8.23 JSON compatibility. Crypto verification is a separate gate.
use indexmap::IndexMap;
use serde::{
    Deserialize, Deserializer,
    de::{MapAccess, Visitor},
};
use serde_json::{Value, value::RawValue};
use std::fmt;

pub(crate) struct Object(pub IndexMap<String, Box<RawValue>>);

// Retain occurrences until every registered value has been type checked. A Value
// map would hide an invalid first occurrence behind a valid duplicate.
struct Ordered(Vec<(String, Box<RawValue>)>);
impl<'de> Deserialize<'de> for Ordered {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        struct ObjectVisitor;
        impl<'de> Visitor<'de> for ObjectVisitor {
            type Value = Ordered;
            fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
                f.write_str("a JSON object")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Ordered, M::Error> {
                let mut values = Vec::new();
                while let Some(pair) = map.next_entry()? {
                    values.push(pair);
                }
                Ok(Ordered(values))
            }
        }
        d.deserialize_map(ObjectVisitor)
    }
}

impl Object {
    pub fn parse(bytes: &[u8], header: bool) -> Option<Self> {
        if !wire_depth_ok(bytes) {
            return None;
        }
        let ordered: Ordered = serde_json::from_slice(bytes).ok()?;
        let mut values = IndexMap::new();
        for (key, raw) in ordered.0 {
            let value: Value = serde_json::from_str(raw.get()).ok()?;
            let valid = if header {
                !matches!(key.as_str(), "alg" | "cty" | "kid" | "typ" | "x5t" | "zip")
                    || value.is_string()
                    || value.is_null()
            } else {
                match key.as_str() {
                    "exp" | "nbf" | "iat" => integer_date(&value).is_some(),
                    "iss" | "azp" | "jti" => value.is_string() || value.is_null(),
                    "sub" => value.is_string() || value.is_number() || value.is_null(),
                    "aud" => {
                        value.is_string()
                            || value.is_null()
                            || value
                                .as_array()
                                .is_some_and(|a| a.iter().all(|v| v.is_string() || v.is_null()))
                    }
                    _ => true,
                }
            };
            if !valid {
                return None;
            }
            values.insert(key, raw);
        }
        Some(Self(values))
    }

    pub fn value(&self, key: &str) -> Option<Value> {
        serde_json::from_str(self.0.get(key)?.get()).ok()
    }
    pub fn string(&self, key: &str) -> Option<String> {
        self.value(key)?.as_str().map(str::to_owned)
    }
    pub fn date(&self, key: &str) -> Option<i64> {
        // EpochTime clamps negative dates to the Unix epoch and large dates to
        // DateTime.MaxValue. Lifetime comparisons need no subsecond precision here.
        Some(integer_date(&self.value(key)?)?.clamp(0, 253_402_300_799))
    }
    pub fn name(&self) -> Option<String> {
        self.claims("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name")
            .into_iter()
            .next()
    }

    // Inbound mapping and lookup both use ordinal, case-sensitive names in the
    // reference's default CaseSensitiveClaimsIdentity. Preserve alias wire order.
    pub fn claims(&self, wanted: &str) -> Vec<String> {
        self.all_claims()
            .into_iter()
            .filter_map(|(kind, value)| (kind == wanted).then_some(value))
            .collect()
    }

    pub fn logout_fallback(&self) -> Vec<(String, String)> {
        // Unknown custom claim types pass through. The inbound alias map below
        // remains explicitly bounded to reference-covered IdentityModel aliases.
        let mut claims = self.all_claims();
        crate::dotnet_claim_sort::sort(&mut claims);
        claims
    }
    fn all_claims(&self) -> Vec<(String, String)> {
        let mut result = Vec::new();
        for (key, raw) in &self.0 {
            // IdentityModel 8.23.0 pinned inbound map (Microsoft, MIT).
            // All 73 scalar aliases are covered by the shared 298-case reference.
            // See THIRD-PARTY-NOTICES.md; matching is ordinal and case-sensitive.
            let mapped = match key.as_str() {
                "actort" => "http://schemas.xmlsoap.org/ws/2009/09/identity/claims/actor",
                "birthdate" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/dateofbirth",
                "email" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress",
                "family_name" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/surname",
                "gender" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/gender",
                "given_name" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/givenname",
                "nameid" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier",
                "sub" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier",
                "website" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/webpage",
                "unique_name" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name",
                "oid" => "http://schemas.microsoft.com/identity/claims/objectidentifier",
                "scp" => "http://schemas.microsoft.com/identity/claims/scope",
                "tid" => "http://schemas.microsoft.com/identity/claims/tenantid",
                "acr" => "http://schemas.microsoft.com/claims/authnclassreference",
                "adfs1email" => "http://schemas.xmlsoap.org/claims/EmailAddress",
                "adfs1upn" => "http://schemas.xmlsoap.org/claims/UPN",
                "amr" => "http://schemas.microsoft.com/claims/authnmethodsreferences",
                "authmethod" => {
                    "http://schemas.microsoft.com/ws/2008/06/identity/claims/authenticationmethod"
                }
                "certapppolicy" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/extension/applicationpolicy"
                }
                "certauthoritykeyidentifier" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/extension/authoritykeyidentifier"
                }
                "certbasicconstraints" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/extension/basicconstraints"
                }
                "certeku" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/extension/eku"
                }
                "certissuer" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/field/issuer"
                }
                "certissuername" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/field/issuername"
                }
                "certkeyusage" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/extension/keyusage"
                }
                "certnotafter" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/field/notafter"
                }
                "certnotbefore" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/field/notbefore"
                }
                "certpolicy" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/extension/certificatepolicy"
                }
                "certpublickey" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/rsa",
                "certrawdata" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/field/rawdata"
                }
                "certserialnumber" => {
                    "http://schemas.microsoft.com/ws/2008/06/identity/claims/serialnumber"
                }
                "certsignaturealgorithm" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/field/signaturealgorithm"
                }
                "certsubject" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/field/subject"
                }
                "certsubjectaltname" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/extension/san"
                }
                "certsubjectkeyidentifier" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/extension/subjectkeyidentifier"
                }
                "certsubjectname" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/field/subjectname"
                }
                "certtemplateinformation" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/extension/certificatetemplateinformation"
                }
                "certtemplatename" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/extension/certificatetemplatename"
                }
                "certthumbprint" => {
                    "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/thumbprint"
                }
                "certx509version" => {
                    "http://schemas.microsoft.com/2012/12/certificatecontext/field/x509version"
                }
                "clientapplication" => {
                    "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-client-application"
                }
                "clientip" => {
                    "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-client-ip"
                }
                "clientuseragent" => {
                    "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-client-user-agent"
                }
                "commonname" => "http://schemas.xmlsoap.org/claims/CommonName",
                "denyonlyprimarygroupsid" => {
                    "http://schemas.microsoft.com/ws/2008/06/identity/claims/denyonlyprimarygroupsid"
                }
                "denyonlyprimarysid" => {
                    "http://schemas.microsoft.com/ws/2008/06/identity/claims/denyonlyprimarysid"
                }
                "denyonlysid" => {
                    "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/denyonlysid"
                }
                "devicedispname" => {
                    "http://schemas.microsoft.com/2012/01/devicecontext/claims/displayname"
                }
                "deviceid" => {
                    "http://schemas.microsoft.com/2012/01/devicecontext/claims/identifier"
                }
                "deviceismanaged" => {
                    "http://schemas.microsoft.com/2012/01/devicecontext/claims/ismanaged"
                }
                "deviceostype" => {
                    "http://schemas.microsoft.com/2012/01/devicecontext/claims/ostype"
                }
                "deviceosver" => {
                    "http://schemas.microsoft.com/2012/01/devicecontext/claims/osversion"
                }
                "deviceowner" => {
                    "http://schemas.microsoft.com/2012/01/devicecontext/claims/userowner"
                }
                "deviceregid" => {
                    "http://schemas.microsoft.com/2012/01/devicecontext/claims/registrationid"
                }
                "endpointpath" => {
                    "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-endpoint-absolute-path"
                }
                "forwardedclientip" => {
                    "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-forwarded-client-ip"
                }
                "group" => "http://schemas.xmlsoap.org/claims/Group",
                "groupsid" => "http://schemas.microsoft.com/ws/2008/06/identity/claims/groupsid",
                "idp" => "http://schemas.microsoft.com/identity/claims/identityprovider",
                "insidecorporatenetwork" => {
                    "http://schemas.microsoft.com/ws/2012/01/insidecorporatenetwork"
                }
                "isregistereduser" => {
                    "http://schemas.microsoft.com/2012/01/devicecontext/claims/isregistereduser"
                }
                "ppid" => {
                    "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/privatepersonalidentifier"
                }
                "primarygroupsid" => {
                    "http://schemas.microsoft.com/ws/2008/06/identity/claims/primarygroupsid"
                }
                "primarysid" => {
                    "http://schemas.microsoft.com/ws/2008/06/identity/claims/primarysid"
                }
                "proxy" => "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-proxy",
                "pwdchgurl" => "http://schemas.microsoft.com/ws/2012/01/passwordchangeurl",
                "pwdexpdays" => "http://schemas.microsoft.com/ws/2012/01/passwordexpirationdays",
                "pwdexptime" => "http://schemas.microsoft.com/ws/2012/01/passwordexpirationtime",
                "relyingpartytrustid" => {
                    "http://schemas.microsoft.com/2012/01/requestcontext/claims/relyingpartytrustid"
                }
                "role" => "http://schemas.microsoft.com/ws/2008/06/identity/claims/role",
                "roles" => "http://schemas.microsoft.com/ws/2008/06/identity/claims/role",
                "upn" => "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn",
                "winaccountname" => {
                    "http://schemas.microsoft.com/ws/2008/06/identity/claims/windowsaccountname"
                }
                other => other,
            };

            if let Ok(items) = serde_json::from_str::<Vec<Box<RawValue>>>(raw.get()) {
                for item in items {
                    if let Some(value) = claim_string(&item) {
                        result.push((mapped.to_owned(), value));
                    }
                }
            } else if let Some(value) = claim_string(raw) {
                result.push((mapped.to_owned(), value));
            }
        }
        result
    }
}

fn wire_depth_ok(bytes: &[u8]) -> bool {
    // Scan the original representation, before nested duplicate keys can erase
    // earlier objects. JSON syntax/UTF-8 are still checked by serde below.
    let (mut depth, mut quoted, mut escaped) = (0_i32, false, false);
    for &byte in bytes {
        if quoted {
            if escaped {
                escaped = false;
            } else if byte == b'\\' {
                escaped = true;
            } else if byte == b'"' {
                quoted = false;
            }
        } else {
            match byte {
                b'"' => quoted = true,
                b'{' | b'[' => {
                    depth += 1;
                    if depth > 64 {
                        return false;
                    }
                }
                b'}' | b']' => depth -= 1,
                _ => {}
            }
        }
    }
    true
}

fn integer_date(value: &Value) -> Option<i64> {
    if let Some(n) = value.as_i64() {
        return Some(n);
    }
    let number = match value {
        Value::String(s) => {
            if let Ok(n) = s.trim().parse::<i64>() {
                return Some(n);
            }
            numeric_string(s)?.parse::<f64>().ok()?
        }
        Value::Number(n) => n.as_f64()?,
        _ => return None,
    }
    .round_ties_even();
    if !number.is_finite()
        || !(-9_223_372_036_854_775_808.0..9_223_372_036_854_775_808.0).contains(&number)
    {
        return None;
    }
    Some(number as i64)
}

fn numeric_string(value: &str) -> Option<String> {
    // Reference process culture is invariant. NumberStyles.Float|AllowThousands
    // accepts grouping in the integer portion, never in fraction or exponent.
    let value = value.trim();
    let split = value.find(['.', 'e', 'E']).unwrap_or(value.len());
    let (integer, rest) = value.split_at(split);
    if rest.contains(',') {
        return None;
    }
    let digits = integer.strip_prefix(['+', '-']).unwrap_or(integer);
    if digits.starts_with(',') {
        return None;
    }
    Some(format!("{}{rest}", integer.replace(',', "")))
}

fn claim_string(raw: &RawValue) -> Option<String> {
    let value: Value = serde_json::from_str(raw.get()).ok()?;
    Some(match value {
        Value::Null => String::new(),
        Value::String(s) => s,
        Value::Bool(v) => v.to_string(),
        Value::Number(v) => {
            // Parse integer wire text first: serde represents -0 as floating
            // negative zero, while IdentityModel's Int64 path produces zero.
            if let Ok(n) = raw.get().parse::<i64>() {
                n.to_string()
            } else {
                v.as_f64()?.to_string()
            }
        }
        _ => raw.get().to_owned(),
    })
}
