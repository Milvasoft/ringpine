Gem::Specification.new do |s|
  s.name = "ringpine-client"
  s.version = "0.1.0"
  s.summary = "Logger that sends to the Ringpine log server."
  s.authors = ["Ringpine contributors"]
  s.license = "Apache-2.0"
  s.required_ruby_version = ">= 3.0"
  s.files = Dir["lib/**/*.rb"] + ["README.md"]
  s.add_dependency "logger"
end
