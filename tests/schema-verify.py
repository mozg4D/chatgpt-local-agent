#!/usr/bin/env python3
import json
from pathlib import Path
from jsonschema import Draft202012Validator, FormatChecker, ValidationError

ROOT=Path(__file__).resolve().parents[1]
SC=ROOT/'schemas'
checker=FormatChecker()

def schema(name):
    obj=json.loads((SC/name).read_text())
    Draft202012Validator.check_schema(obj)
    return Draft202012Validator(obj, format_checker=checker)

def ok(name, validator, value):
    validator.validate(value); print('PASS ',name)

def bad(name, validator, value):
    try: validator.validate(value)
    except ValidationError: print('PASS ',name); return
    raise AssertionError(f'{name}: unexpectedly valid')

job=schema('job-v3.schema.json')
result=schema('result-v3.schema.json')
ledger=schema('ledger-v1.schema.json')
delivery=schema('delivery-v3.schema.json')
now='2026-08-23T12:00:00Z'; sha='a'*64
valid_job={'protocol_version':3,'job_id':'schema-smoke','timeout_ms':60000,'actions':[{'id':'a1','type':'core.sleep','params':{'milliseconds':1}}],'metadata':{}}
ok('job valid',job,valid_job)
ok('job title valid',job,{**valid_job,'metadata':{'title':'Build Frame tests'}})
bad('job title newline rejected',job,{**valid_job,'metadata':{'title':'bad\ntitle'}})
bad('job title too long rejected',job,{**valid_job,'metadata':{'title':'x'*121}})
bad('job unknown field rejected',job,{**valid_job,'kind':'legacy'})
bad('job bad id rejected',job,{**valid_job,'job_id':'bad id'})
bad('job timeout bound',job,{**valid_job,'timeout_ms':604800001})
valid_result={'protocol_version':3,'job_id':'schema-smoke','job_sha256':sha,'status':'COMPLETED','timestamps':{'received_at':now,'finished_at':now},'summary':'ok','actions':[{'id':'a1','type':'core.sleep','status':'COMPLETED','duration_ms':1,'summary':'ok'}],'artifacts':[],'metadata':{}}
ok('result valid',result,valid_result)

valid_delivery={'protocol_version':3,'delivery_id':'d-123','chat_identity':'https://chatgpt.com/c/schema','created_at':now,'result_count':1,'results':[valid_result]}
ok('delivery bundle valid',delivery,valid_delivery)
bad('delivery unknown field rejected',delivery,{**valid_delivery,'kind':'legacy'})
bad('delivery bad id rejected',delivery,{**valid_delivery,'delivery_id':'bad id'})
bad('result uppercase sha rejected',result,{**valid_result,'job_sha256':'A'*64})
bad('result long summary rejected',result,{**valid_result,'summary':'x'*4097})
valid_ledger={'version':1,'job_id':'schema-smoke','sha256':sha,'status':'RECEIVED','chat_identity':None,'timestamps':{'received_at':now,'updated_at':now},'current_action':None,'total_actions':0,'delivery':{'status':'NONE','attempts':0,'session_id':None,'lease_expires_at':None}}
ok('ledger valid explicit nulls',ledger,valid_ledger)
ok('ledger title valid',ledger,{**valid_ledger,'title':'Build Frame tests'})
bad('ledger missing current_action rejected',ledger,{k:v for k,v in valid_ledger.items() if k!='current_action'})
bad('ledger bad sha rejected',ledger,{**valid_ledger,'sha256':'g'*64})
bad('ledger oversized chat identity rejected',ledger,{**valid_ledger,'chat_identity':'x'*1025})
print('=== 18 schema semantic PASS ===')
