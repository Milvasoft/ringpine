Gem::Specification.new do |s|
  s.name = "ringpine-client"
  s.version = "0.1.2"
  s.summary = "Logger that sends to the Ringpine log server."
  s.authors = ["Milvasoft"]
  s.homepage = "https://github.com/Milvasoft/ringpine"
  s.metadata = { "source_code_uri" => "https://github.com/Milvasoft/ringpine/tree/master/sdks/ruby", "bug_tracker_uri" => "https://github.com/Milvasoft/ringpine/issues" }
  s.license = "Apache-2.0"
  s.required_ruby_version = ">= 3.0"
  s.files = Dir["lib/**/*.rb"] + ["README.md", "LICENSE"]
  s.add_dependency "logger"
end
